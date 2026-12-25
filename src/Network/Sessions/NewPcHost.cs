using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Platform;

namespace PcSwitch.Network.Sessions;

/// <summary>
/// Tout ce que fait le nouveau PC sur le réseau : se faire trouver, afficher un code, demander l'accord de l'utilisateur,
/// puis recevoir. Après un redémarrage, retrouve l'association enregistrée et attend son ancien PC sans code.
/// </summary>
public sealed class NewPcHost : IDisposable
{
    private readonly INetworkView _network;
    private readonly SessionFiles _files;
    private readonly string _name;
    private readonly Func<SavedSession, NewPcSession> _createSession;
    private readonly Identity _me;
    private readonly Guid _id;
    private readonly NewPcListener _listener;
    private readonly DiscoveryResponder _responder;
    private volatile NewPcSession? _session;

    public NewPcHost(INetworkView network, SessionFiles files, string name, Func<SavedSession, NewPcSession> createSession)
    {
        _network = network;
        _files = files;
        _name = name;
        _createSession = createSession;
        var saved = ProtectedFile.Load<SavedSession>(files.Association);
        if (saved is { Role: PcRole.New })
        {
            _me = saved.Me;
            _id = saved.NewPcId;
        }
        else
        {
            saved = null;
            _me = Identity.Create();
            _id = Guid.NewGuid();
        }

        _listener = new NewPcListener(network, _me, Desk, name);
        _listener.PairingRequested += request => PairingRequested?.Invoke(request);
        _listener.PairingFailed += failure => PairingFailed?.Invoke(failure);
        _listener.Connected += connection =>
        {
            if (_session is { } session) session.OnConnected(connection);
            else connection.Dispose();
        };
        _responder = new DiscoveryResponder(network, Describe);
        if (saved is null) return;
        _session = createSession(saved);
        _listener.Trust(saved.SessionId, saved.PeerFingerprint);
    }

    public PairingDesk Desk { get; } = new();

    /// <summary>Le transfert associé, ou null tant qu'aucun ancien PC n'a été accepté.</summary>
    public NewPcSession? Session => _session;

    public int Port => _listener.Port;

    /// <summary>Un ancien PC connaît le code : appeler <see cref="Accept"/> ou <see cref="PairingRequest.Refuse"/>.</summary>
    public event Action<PairingRequest>? PairingRequested;
    public event Action<PairingFailure>? PairingFailed;

    public void Start()
    {
        _listener.Start();
        _responder.Start();
        _session?.Start();
    }

    private Announcement Describe() => new(_id, _name, _listener.Port, _listener.IsPaired ? WaitingFor.PairedPc : WaitingFor.Code,
        [.. _network.Adapters().OrderByDescending(a => LocalAdapter.Preference(a.Kind)).Take(8).Select(a => new AdvertisedAddress(a.Address.ToString(), a.PrefixLength, a.Kind, a.BitsPerSecond))]);

    /// <summary>L'utilisateur a cliqué sur « Accepter ». Faux si l'ancien PC est parti entre-temps.</summary>
    public bool Accept(PairingRequest request)
    {
        if (_session is not null || request.IsAnswered) return false;
        CleanUpPreviousTransfer();
        var saved = new SavedSession
        {
            Role = PcRole.New,
            SessionId = request.Result.SessionId,
            Certificate = _me.Certificate,
            PrivateKey = _me.PrivateKey,
            PeerFingerprint = request.Result.PeerFingerprint,
            PeerName = request.PeerName,
            NewPcId = _id,
        };
        // Tout doit être prêt avant de répondre : l'ancien PC se connecte aussitôt.
        ProtectedFile.Save(_files.Association, saved);
        var session = _createSession(saved);
        _session = session;
        if (request.Accept() is null)
        {
            _session = null;
            session.Dispose();
            ProtectedFile.Delete(_files.Association);
            return false;
        }
        session.Start();
        return true;
    }

    /// <summary>
    /// Un transfert précédent a perdu son association : on retire ses fichiers commencés. Ce qui était déjà copié
    /// sera reconnu à l'identique et ne sera pas recopié.
    /// </summary>
    private void CleanUpPreviousTransfer()
    {
        if (!File.Exists(_files.Journal)) return;
        try
        {
            using var journal = TransferJournal.Open(_files.Journal);
            using var engine = new ReceiverEngine(journal, new TransferOptions());
            engine.DiscardUnfinished();
        }
        catch (Exception e)
        {
            Log.Write("Nettoyage du transfert précédent", e);
        }
        TransferJournal.Delete(_files.Journal);
    }

    public void Dispose()
    {
        _responder.Dispose();
        _listener.Dispose();
        _session?.Dispose();
    }
}
