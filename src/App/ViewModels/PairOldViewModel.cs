using System.Net;
using System.Windows.Input;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

/// <summary>Un nouveau PC trouvé sur le réseau.</summary>
public sealed class FoundPc(DiscoveredPc pc) : ObservableObject
{
    private DiscoveredPc _pc = pc;

    public Guid Id => _pc.Announcement.Id;
    public string Name => _pc.Announcement.Name;
    public int Port => _pc.Announcement.Port;
    public override string ToString() => $"{Name}. {Detail}";
    public IReadOnlyList<NetworkPath> Paths => _pc.Paths;
    public bool IsFree => _pc.Announcement.State == WaitingFor.Code;
    public LinkKind Kind => Paths.Count > 0 ? Paths[0].Kind : LinkKind.Unknown;

    public string Detail => !IsFree ? "Déjà associé à un autre ancien PC" : Kind switch
    {
        LinkKind.Ethernet => "Trouvé par câble",
        LinkKind.WiFi => "Trouvé en Wi-Fi",
        _ => "Trouvé sur votre réseau",
    };

    public void Update(DiscoveredPc pc)
    {
        _pc = pc;
        RaiseAll();
    }
}

public enum PairStep { Ready, Connecting, WaitingForAcceptance }

/// <summary>Écran 2, sur l'ancien PC : trouver le nouveau PC et taper son code.</summary>
public sealed class PairOldViewModel : PageViewModel
{
    /// <summary>Au bout de ce délai sans résultat, on propose de l'aide.</summary>
    private const int HelpAfterMs = 15_000;

    private readonly AppEnvironment _env;
    private readonly DiscoveryClient _discovery;
    private readonly Action<SavedSession> _paired;
    private readonly CancellationTokenSource _stop = new();
    private readonly AsyncCommand _connect;
    private readonly long _since = Environment.TickCount64;
    private IReadOnlyList<FoundPc> _pcs = [];
    private FoundPc? _selected;
    private string _code = "", _address = "";
    private string? _error;
    private PairStep _step;
    private bool _useAddress, _needsHelp, _hasNetwork = true;
    private CancellationTokenSource? _attempt;

    public PairOldViewModel(AppEnvironment env, DiscoveryClient discovery, Action<SavedSession> paired, Action back)
    {
        _env = env;
        _discovery = discovery;
        _paired = paired;
        _connect = new AsyncCommand(ConnectAsync, () => CanConnect);
        BackCommand = new RelayCommand(back);
        CancelCommand = new RelayCommand(() => _attempt?.Cancel());
        UseAddressCommand = new RelayCommand(() => UseAddress = !UseAddress);
        discovery.Changed += OnDiscovery;
        Refresh();
        Own(env.Ui.Every(TimeSpan.FromSeconds(1), Refresh));
    }

    public ICommand ConnectCommand => _connect;
    public ICommand CancelCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand UseAddressCommand { get; }

    public IReadOnlyList<FoundPc> Pcs
    {
        get => _pcs;
        private set
        {
            if (Set(ref _pcs, value)) Raise(nameof(HasPcs), nameof(IsSearching));
        }
    }

    public bool HasPcs => Pcs.Count > 0;
    public bool IsSearching => Pcs.Count == 0 && !UseAddress;

    public FoundPc? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Raise(nameof(CanTypeCode));
            _connect.Refresh();
        }
    }

    public string Code
    {
        get => _code;
        set
        {
            if (!Set(ref _code, new string([.. (value ?? "").Where(char.IsAsciiDigit).Take(6)]))) return;
            if (_code.Length > 0) Error = null;
            _connect.Refresh();
        }
    }

    /// <summary>Adresse recopiée à la main depuis l'écran du nouveau PC.</summary>
    public string Address
    {
        get => _address;
        set
        {
            if (!Set(ref _address, value ?? "")) return;
            Error = null;
            Raise(nameof(CanTypeCode));
            _connect.Refresh();
        }
    }

    public bool UseAddress
    {
        get => _useAddress;
        set
        {
            if (!Set(ref _useAddress, value)) return;
            Error = null;
            Raise(nameof(CanTypeCode), nameof(IsSearching));
            _connect.Refresh();
        }
    }

    public bool CanTypeCode => UseAddress ? Address.Length > 0 : Selected is { IsFree: true };

    /// <summary>Le nouveau PC reste introuvable depuis un moment.</summary>
    public bool NeedsHelp
    {
        get => _needsHelp;
        private set => Set(ref _needsHelp, value);
    }

    public bool HasNetwork
    {
        get => _hasNetwork;
        private set => Set(ref _hasNetwork, value);
    }

    public string? Error
    {
        get => _error;
        private set => Set(ref _error, value);
    }

    public PairStep Step
    {
        get => _step;
        private set
        {
            if (!Set(ref _step, value)) return;
            Raise(nameof(IsReady), nameof(IsConnecting), nameof(IsWaiting));
            _connect.Refresh();
        }
    }

    public bool IsReady => Step == PairStep.Ready;
    public bool IsConnecting => Step == PairStep.Connecting;
    public bool IsWaiting => Step == PairStep.WaitingForAcceptance;

    /// <summary>Nom du nouveau PC dont on attend l'accord.</summary>
    public string PeerName { get; private set; } = "";

    private bool CanConnect => Code.Length == 6 && CanTypeCode && Step == PairStep.Ready;

    private void OnDiscovery() => _env.Ui.Post(Refresh);

    private void Refresh()
    {
        if (_stop.IsCancellationRequested) return;
        var found = _discovery.Found;
        var pcs = new List<FoundPc>();
        foreach (var pc in found)
        {
            var known = Pcs.FirstOrDefault(p => p.Id == pc.Announcement.Id);
            known?.Update(pc);
            pcs.Add(known ?? new FoundPc(pc));
        }
        if (!pcs.SequenceEqual(Pcs)) Pcs = pcs;
        if (Selected is null || !pcs.Contains(Selected)) Selected = pcs.Count(p => p.IsFree) == 1 ? pcs.First(p => p.IsFree) : null;
        else Raise(nameof(CanTypeCode));
        _connect.Refresh();
        HasNetwork = _env.Network.Adapters().Count > 0;
        NeedsHelp = pcs.Count == 0 && Environment.TickCount64 - _since > HelpAfterMs;
    }

    private async Task ConnectAsync()
    {
        IReadOnlyList<NetworkPath> paths;
        int port;
        Guid id = Guid.Empty;
        if (UseAddress)
        {
            if (!TryReadAddress(Address, _env.Network.TcpPort, out var address, out port))
            {
                Error = "Cette adresse n'est pas complète. Recopiez-la exactement, par exemple 192.168.1.23.";
                return;
            }
            if (_env.Network.AdapterFor(address) is not { } adapter)
            {
                Error = "Cette adresse n'est pas sur votre réseau. Vérifiez que les deux PC sont reliés à la même box ou par un câble.";
                return;
            }
            paths = [new NetworkPath(adapter, address, LinkKind.Unknown, 0)];
            _discovery.AskDirectly(address);
        }
        else
        {
            var pc = Selected!;
            (paths, port, id) = (pc.Paths, pc.Port, pc.Id);
        }

        Error = null;
        using var attempt = _attempt = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        Step = PairStep.Connecting;
        try
        {
            string code = Code;
            var saved = await Task.Run(() => OldPcSession.Pair(_env.Files, paths, port, id, code, _env.PcName, name => _env.Ui.Post(() =>
            {
                if (Step != PairStep.Connecting) return;
                PeerName = name;
                Raise(nameof(PeerName));
                Step = PairStep.WaitingForAcceptance;
            }), attempt.Token));
            _paired(saved);
        }
        catch (PairingException e)
        {
            Error = Explain(e);
            if (e.Failure is PairingFailure.WrongCode or PairingFailure.TooManyFailures) Code = "";
        }
        catch (OperationCanceledException)
        {
            if (!_stop.IsCancellationRequested) Error = null;
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            // L'association ne peut pas être enregistrée : le disque de ce PC est sans doute plein.
            Log.Write("Enregistrement de l'association", e);
            Error = "PC Switch n'arrive pas à écrire sur ce PC. Libérez un peu de place (videz la corbeille), puis réessayez.";
        }
        finally
        {
            _attempt = null;
            Step = PairStep.Ready;
        }
    }

    internal static string Explain(PairingException e) => e.Failure switch
    {
        PairingFailure.WrongCode => "Ce code n'est pas le bon. Regardez les six chiffres affichés sur le nouveau PC.",
        PairingFailure.Busy => "Le nouveau PC répond déjà à une autre demande. Attendez quelques secondes, puis réessayez.",
        PairingFailure.TooManyFailures => $"Trop d'essais. Attendez {Fr.Count((long)Math.Ceiling(Math.Max(1, e.RetryAfter.TotalSeconds)), "seconde", "secondes")}, puis tapez le nouveau code affiché.",
        PairingFailure.RefusedByUser => "La demande a été refusée sur le nouveau PC.",
        PairingFailure.VersionMismatch => "Les deux PC n'ont pas la même version de PC Switch. Copiez le même fichier sur les deux.",
        _ => "Le nouveau PC ne répond pas. Vérifiez que PC Switch y est ouvert et affiche un code.",
    };

    /// <summary>Accepte « 192.168.1.23 » ou « 192.168.1.23:47812 », avec des virgules ou des espaces à la place des points.</summary>
    internal static bool TryReadAddress(string text, int usualPort, out IPAddress address, out int port)
    {
        address = IPAddress.None;
        port = usualPort;
        string cleaned = text.Trim().Replace(',', '.').Replace(" ", "");
        string[] halves = cleaned.Split(':');
        if (halves.Length > 2 || (halves.Length == 2 && (!int.TryParse(halves[1], out port) || port is < 1 or > 65535))) return false;
        string[] parts = halves[0].Split('.');
        if (parts.Length != 4 || parts.Any(p => p.Length is 0 or > 3 || !p.All(char.IsAsciiDigit))) return false;
        return IPAddress.TryParse(string.Join('.', parts.Select(p => int.Parse(p, System.Globalization.CultureInfo.InvariantCulture))), out address!);
    }

    public override void Dispose()
    {
        _discovery.Changed -= OnDiscovery;
        _stop.Cancel();
        base.Dispose();
    }
}
