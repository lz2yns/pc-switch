using System.Net;
using System.Text.Json;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Platform;

namespace PcSwitch.Network.Sessions;

/// <summary>
/// Le transfert, vu de l'ancien PC : garde la liaison ouverte, envoie la liste et les fichiers demandés.
/// N'ouvre les fichiers de l'utilisateur qu'en lecture.
/// </summary>
public sealed class OldPcSession : IDisposable
{
    private const string RequestKey = "demande";

    private readonly SessionFiles _files;
    private readonly INetworkView _network;
    private readonly DiscoveryClient? _discovery;
    private readonly TransferOptions _options;
    private readonly SessionTimings _timings;
    private readonly Func<NetworkPath, OldPcHello> _describe;
    private readonly Identity _me;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly Lock _savedGate = new();
    private readonly AutoResetEvent _wake = new(false);

    private SavedSession _saved;
    private Thread? _loop;
    private ControlChannel? _channel;
    private SourceManifest? _manifest;
    private SourceLaneServer? _server;
    private StartTransfer? _request;
    private int _laneTarget, _activeLanes;
    private volatile bool _disposed;
    private TaskCompletionSource<double>? _speedTest;
    private long _lostSince = Environment.TickCount64;
    private int _attempts;

    /// <summary>Liaisons ouvertes depuis la dernière présentation reçue du nouveau PC.</summary>
    private int _unanswered;
    private long _openedAt;

    /// <param name="discovery">Recherche en cours sur le réseau, pour retrouver le nouveau PC s'il change d'adresse. Null = dernière adresse seulement.</param>
    public OldPcSession(SavedSession saved, SessionFiles files, INetworkView network, DiscoveryClient? discovery, TransferOptions options, SessionTimings timings,
        Func<NetworkPath, OldPcHello> describe)
    {
        _saved = saved;
        _me = saved.Me;
        _files = files;
        _network = network;
        _discovery = discovery;
        _options = options;
        _timings = timings;
        _describe = describe;
        if (discovery is not null) discovery.Changed += Wake;
        ReloadRequest();
    }

    /// <summary>
    /// S'associe avec le code tapé par l'utilisateur et enregistre le résultat. Bloquant jusqu'à l'accord donné sur le nouveau PC.
    /// </summary>
    /// <param name="newPcId">Identifiant trouvé par la recherche automatique, ou vide si l'adresse a été tapée à la main.</param>
    public static SavedSession Pair(SessionFiles files, IReadOnlyList<NetworkPath> paths, int port, Guid newPcId, string code, string myName,
        Action<string>? waitingForAcceptance, CancellationToken ct)
    {
        var me = Identity.Create();
        var (result, path) = OldPcConnector.Pair(paths, port, me, code, myName, waitingForAcceptance, ct);
        // Une liste restée d'un transfert précédent n'a plus de sens.
        files.DeleteAll();
        var saved = new SavedSession
        {
            Role = PcRole.Old,
            SessionId = result.SessionId,
            Certificate = me.Certificate,
            PrivateKey = me.PrivateKey,
            PeerFingerprint = result.PeerFingerprint,
            PeerName = result.PeerName,
            NewPcId = newPcId,
            LastAddress = path.Remote.ToString(),
            LastPort = port,
        };
        ProtectedFile.Save(files.Association, saved);
        return saved;
    }

    /// <summary>Quelque chose a changé (connexion, étape, progression).</summary>
    public event Action? Changed;

    /// <summary>Le nouveau PC a mis fin au transfert.</summary>
    public event Action<bool>? PeerFinished;

    public string PeerName => _saved.PeerName;

    /// <summary>Présentation du nouveau PC : disques, emplacements prévus… Gardée même si la liaison est coupée.</summary>
    public NewPcHello? Peer { get; private set; }

    /// <summary>Dernier état reçu du nouveau PC.</summary>
    public Status? Status { get; private set; }

    /// <summary>Le nouveau PC ne peut pas commencer (place insuffisante…).</summary>
    public StartProblem? Problem { get; private set; }

    public bool IsConnected => Channel is { IsOpen: true };

    /// <summary>
    /// La liaison s'ouvre, mais le nouveau PC ne se présente pas : il raccroche à chaque fois, ou se tait bien plus longtemps
    /// que prévu. C'est le programme qui a un problème là-bas, pas le réseau.
    /// </summary>
    public bool IsMute => Volatile.Read(ref _unanswered) switch
    {
        0 => false,
        1 => IsConnected && Environment.TickCount64 - Interlocked.Read(ref _openedAt) > 2 * _timings.IntroduceWithin.TotalMilliseconds,
        _ => true,
    };
    public NetworkPath? Path => Channel is { IsOpen: true } c ? c.Connection.Path : null;

    /// <summary>
    /// Le nouveau PC est là, mais il affiche un code : l'association a été effacée là-bas, la liaison ne reviendra pas toute seule.
    /// Simple indice pour l'écran (la recherche peut être trompée) : rien n'est effacé ici.
    /// </summary>
    public bool NeedsNewCode
    {
        get
        {
            if (IsConnected || _discovery is null) return false;
            var found = _discovery.Found;
            return !found.Any(p => p.Announcement.Id == _saved.NewPcId)
                && found.Any(p => p.Announcement.State == WaitingFor.Code && p.Announcement.Name == PeerNames.Clean(Peer?.Name ?? _saved.PeerName));
        }
    }

    /// <summary>Un transfert a été lancé (éventuellement avant un redémarrage).</summary>
    public bool HasStarted
    {
        get { lock (_gate) return _request is not null; }
    }

    public SourceManifest? Manifest
    {
        get { lock (_gate) return _manifest; }
    }

    private ControlChannel? Channel
    {
        get { lock (_gate) return _channel; }
    }

    /// <summary>Après un redémarrage : retrouve la liste et la demande déjà envoyée.</summary>
    private void ReloadRequest()
    {
        if (!File.Exists(_files.Manifest)) return;
        try
        {
            var manifest = SourceManifest.Open(_files.Manifest);
            if (manifest.GetMeta(RequestKey) is { } saved && Message.Decode(System.Text.Encoding.UTF8.GetBytes(saved)) is StartTransfer request)
            {
                _manifest = manifest;
                _server = new SourceLaneServer(manifest, _options);
                _request = request;
                return;
            }
            manifest.Dispose();
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or JsonException)
        {
            Log.Write("Liste enregistrée illisible", e);
        }
    }

    public void Start()
    {
        _loop = new Thread(ConnectLoop) { IsBackground = true, Name = "PC Switch - liaison" };
        _loop.Start();
    }

    private void Wake()
    {
        if (!_disposed) _wake.Set();
    }

    // ---- Liaison ----

    private void ConnectLoop()
    {
        var state = new LinkWatch();
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                KeepLink(state);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Rien ne doit arrêter cette boucle : sans elle, la liaison ne reviendrait plus jamais.
                Log.Write("Surveillance de la liaison", e);
                _stop.Token.WaitHandle.WaitOne(_timings.RetryConnect);
            }
        }
    }

    private sealed class LinkWatch
    {
        public long BetterSince, ConnectedAt, SearchedAt;
    }

    /// <summary>Un passage de la surveillance : rétablit la liaison si elle est perdue, prépare la relève si elle semble l'être.</summary>
    private void KeepLink(LinkWatch state)
    {
        long now = Environment.TickCount64;
        var current = Channel;
        if (current is not { IsOpen: true })
        {
            state.BetterSince = 0;
            // Si l'autre PC raccroche aussitôt, ne pas le rappeler en boucle.
            if (state.ConnectedAt != 0 && now - state.ConnectedAt < 2 * _timings.RetryConnect.TotalMilliseconds) _stop.Token.WaitHandle.WaitOne(_timings.RetryConnect);
            state.ConnectedAt = 0;
            if (TryConnect(Candidates()) || TryConnect(OtherPort()))
            {
                state.ConnectedAt = Environment.TickCount64;
                return;
            }
            if (now - Interlocked.Read(ref _lostSince) > _timings.SearchEverywhereEvery.TotalMilliseconds && now - state.SearchedAt > _timings.SearchEverywhereEvery.TotalMilliseconds)
            {
                state.SearchedAt = now;
                _discovery?.AskEveryone();
            }
            _wake.WaitOne(_timings.RetryConnect);
            return;
        }

        if (current.SilentFor > _timings.DoubtAfter)
        {
            // L'ancienne liaison reste en place : elle repartira peut-être d'elle-même.
            Log.Write($"Le nouveau PC ne répond plus depuis {current.SilentFor.TotalSeconds:0} s, essai d'une deuxième liaison");
            TryConnect(Candidates(), () => current is { IsOpen: true } && current.SilentFor <= _timings.DoubtAfter);
            _wake.WaitOne(_timings.RetryConnect);
            return;
        }

        // Un câble vient-il d'être branché ? On ouvre d'abord le nouveau chemin ; l'ancien ne se ferme que si le nouveau marche.
        var better = Candidates().Where(p => p.Path.Preference > current.Connection.Path.Preference).ToList();
        if (better.Count == 0) state.BetterSince = 0;
        else if (state.BetterSince == 0) state.BetterSince = now;
        else if (now - state.BetterSince >= _timings.BetterPathAfter.TotalMilliseconds)
        {
            Log.Write("Meilleure liaison disponible : " + better[0].Path.Local.Name);
            TryConnect(better);
            state.BetterSince = 0;
        }
        _wake.WaitOne(TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Le nouveau PC a pu être rouvert sur un autre port, et la recherche automatique ne pas passer : les ports possibles
    /// sont essayés à tour de rôle, un passage sur deux.
    /// </summary>
    private List<(NetworkPath Path, int Port)> OtherPort()
    {
        var others = NewPcListener.PossiblePorts(_network.TcpPort).Where(p => p != _saved.LastPort).ToList();
        if (++_attempts % 2 != 0 || others.Count == 0 || !IPAddress.TryParse(_saved.LastAddress, out var last) || _network.AdapterFor(last) is not { } adapter) return [];
        return [(new NetworkPath(adapter, last, LinkKind.Unknown, 0), others[(_attempts / 2 - 1) % others.Count])];
    }

    /// <summary>Chemins possibles : ceux trouvés par la recherche, puis la dernière adresse connue.</summary>
    private List<(NetworkPath Path, int Port)> Candidates()
    {
        var candidates = new List<(NetworkPath, int)>();
        foreach (var pc in _discovery?.Found ?? [])
            if (pc.Announcement.Id == _saved.NewPcId && _saved.NewPcId != Guid.Empty) candidates.AddRange(pc.Paths.Select(p => (p, pc.Announcement.Port)));
        if (IPAddress.TryParse(_saved.LastAddress, out var last) && _network.AdapterFor(last) is { } adapter && !candidates.Exists(c => c.Item1.Remote.Equals(last)))
            candidates.Add((new NetworkPath(adapter, last, LinkKind.Unknown, 0), _saved.LastPort));
        return candidates;
    }

    /// <param name="isUseless">Demandé avant chaque essai : la liaison actuelle est-elle revenue entre-temps ?</param>
    private bool TryConnect(IReadOnlyList<(NetworkPath Path, int Port)> candidates, Func<bool>? isUseless = null)
    {
        foreach (var (path, port) in candidates)
        {
            if (isUseless?.Invoke() == true) return false;
            try
            {
                var connection = OldPcConnector.Open([path], port, _me, _saved.PeerFingerprint, ConnectionKind.Control, _saved.SessionId, _stop.Token);
                Adopt(connection, port);
                return true;
            }
            catch (PairingException)
            {
                // Injoignable par ici pour l'instant ; la raison est dans le journal technique.
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return false;
    }

    private void Adopt(PeerConnection connection, int port)
    {
        var channel = new ControlChannel(connection, _timings);
        channel.Received += m => OnMessage(channel, m);
        channel.Closed += OnClosed;
        ControlChannel? previous;
        lock (_gate)
        {
            if (_disposed)
            {
                connection.Dispose();
                return;
            }
            previous = _channel;
            _channel = channel;
            _laneTarget = 0;
        }
        previous?.Dispose();
        _attempts = 0;
        Interlocked.Exchange(ref _openedAt, Environment.TickCount64);
        Interlocked.Increment(ref _unanswered);
        long lost = Interlocked.Exchange(ref _lostSince, 0);
        Log.Write($"Liaison établie avec {connection.Path.Remote}:{port} par {connection.Path.Local.Name} ({connection.Path.Local.Kind})"
            + (lost == 0 ? ", à la place de la précédente" : $" après {(Environment.TickCount64 - lost) / 1000.0:0.0} s"));
        string address = connection.Path.Remote.ToString();
        Remember(s => s with { LastAddress = address, LastPort = port }); // Avant tout échange : les flux de contenu s'en servent.

        // Les signes de vie partent tout de suite : se présenter peut prendre du temps (disque endormi, Steam à lire).
        channel.Start();
        Changed?.Invoke();
        channel.Send(Introduce(connection.Path));
    }

    private OldPcHello Introduce(NetworkPath path)
    {
        try
        {
            return _describe(path);
        }
        catch (Exception e)
        {
            Log.Write("Présentation de ce PC", e);
            return new OldPcHello(Environment.MachineName, path.Kind, false);
        }
    }

    /// <summary>Complète l'association enregistrée. Un seul changement à la fois : aucun n'est perdu.</summary>
    private void Remember(Func<SavedSession, SavedSession> change)
    {
        lock (_savedGate)
        {
            var saved = change(_saved);
            // Après la fermeture, ne rien réécrire : l'association vient peut-être d'être effacée.
            if (_disposed || saved == _saved) return;
            _saved = saved;
            try
            {
                ProtectedFile.Save(_files.Association, saved);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write("Enregistrement de l'association", e);
            }
        }
    }

    private void OnClosed(ControlChannel channel)
    {
        lock (_gate)
        {
            if (_channel != channel) return;
            _channel = null;
            _laneTarget = 0;
        }
        Interlocked.Exchange(ref _lostSince, Environment.TickCount64);
        Changed?.Invoke();
        Wake();
    }

    private void OnMessage(ControlChannel channel, Message message)
    {
        if (Channel != channel) return;
        switch (message)
        {
            case NewPcHello hello:
                Volatile.Write(ref _unanswered, 0);
                Peer = hello with { Name = PeerNames.Clean(hello.Name) };
                Remember(s => s with { NewPcId = hello.InstanceId });
                if (channel.Connection.Learn(hello.Link, hello.LinkSpeed)) channel.Send(Introduce(channel.Connection.Path));
                // La demande s'est perdue dans une coupure, ou le journal du nouveau PC a dû être refait : on la renvoie.
                if (hello.Phase == TransferPhase.WaitingForChoice && _request is { } request) channel.Send(request);
                break;
            case NewPcChanged changed:
                if (Peer is { } known) Peer = known with { Drives = changed.Drives, Places = changed.Places, Steam = changed.Steam };
                break;
            case SendList from:
                StartSendingList(channel, from);
                return;
            case Lanes lanes:
                lock (_gate) _laneTarget = Math.Clamp(lanes.Count, 0, _options.MaxLanes);
                EnsureLanes(channel);
                return;
            case Status status:
                lock (_gate)
                {
                    if (_channel != channel) return; // Message d'une liaison déjà remplacée.
                    Status = status;
                }
                break;
            case SpeedTestResult speed:
                _speedTest?.TrySetResult(speed.BytesPerSecond);
                return;
            case StartProblem problem:
                Forget();
                Problem = problem;
                break;
            case Farewell farewell:
                PeerFinished?.Invoke(farewell.Completed);
                return;
            default:
                return;
        }
        Changed?.Invoke();
    }

    // ---- Avant le transfert ----

    /// <summary>Mesure la vitesse réelle entre les deux PC, en octets par seconde. Null si la mesure n'a pas abouti.</summary>
    public async Task<double?> MeasureSpeedAsync(CancellationToken ct = default)
    {
        var channel = Channel;
        if (channel is null) return null;
        var result = _speedTest = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (!await Task.Run(() => channel.SendFiller(_timings.SpeedTest), ct).ConfigureAwait(false)) return null;
            double speed = await result.Task.WaitAsync(_timings.SilenceLimit, ct).ConfigureAwait(false);
            return speed > 0 ? speed : null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lance le transfert des éléments cochés. La demande est enregistrée : elle survit à une coupure ou un redémarrage.
    /// La session devient responsable de la liste ; si la demande est refusée, la même liste peut resservir.
    /// </summary>
    public void Begin(SourceManifest manifest, StartTransfer request)
    {
        manifest.SetMeta(RequestKey, System.Text.Encoding.UTF8.GetString(request.Encode()));
        lock (_gate)
        {
            if (_manifest != manifest)
            {
                _server?.Dispose();
                _manifest?.Dispose();
                _manifest = manifest;
                _server = new SourceLaneServer(manifest, _options);
            }
            _request = request;
        }
        Problem = null;
        Channel?.Send(request);
        Changed?.Invoke();
    }

    /// <summary>La demande n'a pas pu être satisfaite : l'utilisateur doit revoir ses choix.</summary>
    private void Forget()
    {
        lock (_gate)
        {
            _request = null;
            _manifest?.SetMeta(RequestKey, null);
        }
    }

    // ---- Envoi de la liste ----

    private void StartSendingList(ControlChannel channel, SendList from)
    {
        var manifest = Manifest;
        if (manifest is null) return;
        new Thread(() =>
        {
            try
            {
                bool sent = SendPages(from.AfterDirectory, manifest.SelectedDirectoriesAfter, channel.Send, d => d.Id)
                            && SendPages(from.AfterSkipped, manifest.SelectedSkippedAfter, channel.Send, s => s.Id)
                            && SendPages(from.AfterFile, manifest.SelectedFilesAfter, channel.Send, f => f.Id);
                if (!sent) return;
                var (directories, skipped, files, bytes) = manifest.CountSelected();
                channel.Send(new ListComplete(directories, skipped, files, bytes));
            }
            catch (Exception e) when (!channel.IsOpen || _disposed)
            {
                Log.Write("Envoi de la liste interrompu", e);
            }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or ObjectDisposedException)
            {
                Log.Write("Envoi de la liste", e);
                channel.Dispose();
            }
        }) { IsBackground = true, Name = "PC Switch - envoi de la liste" }.Start();
    }

    private static bool SendPages<T>(long after, Func<long, int, List<T>> read, Func<IReadOnlyList<T>, bool> send, Func<T, long> id)
    {
        while (read(after, ManifestTransfer.PageSize) is { Count: > 0 } page)
        {
            if (!send(page)) return false;
            after = id(page[^1]);
        }
        return true;
    }

    // ---- Flux de données ----

    /// <summary>Garde ouverts autant de flux que le nouveau PC en demande.</summary>
    private void EnsureLanes(ControlChannel channel)
    {
        lock (_gate)
        {
            if (_disposed || _server is null) return;
            while (_channel == channel && channel.IsOpen && _activeLanes < _laneTarget)
            {
                _activeLanes++;
                var server = _server;
                new Thread(() => ServeLane(channel, server)) { IsBackground = true, Name = "PC Switch - flux" }.Start();
            }
        }
    }

    private void ServeLane(ControlChannel channel, SourceLaneServer server)
    {
        bool failed = false;
        try
        {
            var path = channel.Connection.Path;
            using var connection = OldPcConnector.Open([path], _saved.LastPort, _me, _saved.PeerFingerprint, ConnectionKind.Data, _saved.SessionId, channel.Lost);
            server.Run(connection.Stream, channel.Lost);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            failed = true;
            if (channel.IsOpen) Log.WriteRepeated("Flux interrompu", e);
        }
        if (failed) channel.Lost.WaitHandle.WaitOne(_options.ReconnectDelay);
        lock (_gate) _activeLanes--;
        if (Channel is { } current) EnsureLanes(current);
    }

    // ---- Commandes ----

    /// <summary>Demande au nouveau PC de faire une pause, de reprendre ou de réessayer. Faux si la liaison est coupée.</summary>
    public bool Ask(CommandKind command) => Channel?.Send(new Command(command)) ?? false;

    /// <summary>Fin du transfert, ou abandon : prévient le nouveau PC et efface l'association et la liste.</summary>
    public void Finish(bool completed)
    {
        var channel = Channel;
        _stop.Cancel();
        channel?.Send(new Farewell(completed));
        channel?.CloseGently(TimeSpan.FromSeconds(3));
        Dispose();
        _files.DeleteAll();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        lock (_savedGate) { } // Un enregistrement en cours se termine ; il n'y en aura plus d'autre.
        if (_discovery is not null) _discovery.Changed -= Wake;
        _stop.Cancel();
        _wake.Set();
        Channel?.Dispose();
        _loop?.Join();
        // Les flux s'arrêtent avec la liaison ; la liste ne se ferme qu'une fois qu'ils ont fini de la lire.
        for (int i = 0; i < 100 && ActiveLanes > 0; i++) Thread.Sleep(50);
        lock (_gate)
        {
            _server?.Dispose();
            _manifest?.Dispose();
        }
    }

    private int ActiveLanes
    {
        get { lock (_gate) return _activeLanes; }
    }
}
