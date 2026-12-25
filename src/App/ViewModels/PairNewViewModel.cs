using System.Windows.Input;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

/// <summary>Une adresse de ce PC, à recopier sur l'ancien si la recherche automatique ne donne rien.</summary>
public sealed record AddressLine(string Where, string Address)
{
    /// <summary>Ce que lit un lecteur d'écran en arrivant sur la ligne.</summary>
    public override string ToString() => $"{Where} : {Address}";
}

/// <summary>Écran 2, sur le nouveau PC : affiche le code, puis demande s'il s'agit bien du bon ancien PC.</summary>
public sealed class PairNewViewModel : PageViewModel
{
    private readonly AppEnvironment _env;
    private readonly NewPcHost _host;
    private PairingRequest? _request;
    private string _code = "", _timeLeft = "";
    private string? _notice;
    private IReadOnlyList<AddressLine> _addresses = [];
    private bool _hasNetwork = true, _wiFiOnly, _isAccepting;

    public PairNewViewModel(AppEnvironment env, NewPcHost host, Action back)
    {
        _env = env;
        _host = host;
        var accept = new AsyncCommand(AcceptAsync, () => Request is not null);
        var refuse = new RelayCommand(Refuse, () => Request is not null && !_isAccepting);
        AcceptCommand = accept;
        RefuseCommand = refuse;
        BackCommand = new RelayCommand(back);
        host.Desk.CodeChanged += OnCodeChanged;
        Own(env.Ui.Every(TimeSpan.FromSeconds(1), Tick));
        Tick();
        RefreshNetwork();
        Own(env.Ui.Every(TimeSpan.FromSeconds(4), RefreshNetwork));
    }

    public ICommand AcceptCommand { get; }
    public ICommand RefuseCommand { get; }
    public ICommand BackCommand { get; }

    /// <summary>Les 6 chiffres à taper sur l'ancien PC.</summary>
    public string Code
    {
        get => _code;
        private set => Set(ref _code, value);
    }

    public string TimeLeft
    {
        get => _timeLeft;
        private set => Set(ref _timeLeft, value);
    }

    /// <summary>Ce qui vient de se passer (mauvais code…), ou null.</summary>
    public string? Notice
    {
        get => _notice;
        private set => Set(ref _notice, value);
    }

    public IReadOnlyList<AddressLine> Addresses
    {
        get => _addresses;
        private set => Set(ref _addresses, value);
    }

    public bool HasNetwork
    {
        get => _hasNetwork;
        private set => Set(ref _hasNetwork, value);
    }

    public bool WiFiOnly
    {
        get => _wiFiOnly;
        private set => Set(ref _wiFiOnly, value);
    }

    /// <summary>Un ancien PC a donné le bon code et attend la réponse.</summary>
    public PairingRequest? Request
    {
        get => _request;
        private set
        {
            if (!Set(ref _request, value)) return;
            Raise(nameof(IsAsking), nameof(PeerName));
            ((AsyncCommand)AcceptCommand).Refresh();
            ((RelayCommand)RefuseCommand).Refresh();
        }
    }

    public bool IsAsking => Request is not null;
    public string PeerName => Request?.PeerName ?? "";

    private void OnCodeChanged() => _env.Ui.Post(Tick);

    private void Tick()
    {
        Code = _host.Desk.Code;
        var left = _host.Desk.TimeLeft;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        TimeLeft = left.TotalMinutes >= 1
            ? $"Un nouveau code apparaîtra dans {Fr.Count((long)Math.Ceiling(left.TotalMinutes), "minute", "minutes")}."
            : $"Un nouveau code apparaîtra dans {Fr.Count((long)Math.Ceiling(left.TotalSeconds), "seconde", "secondes")}.";
    }

    private void RefreshNetwork()
    {
        var adapters = _env.Network.Adapters();
        var useful = adapters.Where(a => a.Kind != LinkKind.Virtual).OrderByDescending(a => LocalAdapter.Preference(a.Kind)).ToList();
        if (useful.Count == 0) useful = [.. adapters];
        HasNetwork = useful.Count > 0;
        WiFiOnly = HasNetwork && useful.All(a => a.Kind == LinkKind.WiFi);
        string port = _host.Port == _env.Network.TcpPort ? "" : ":" + _host.Port;
        var lines = useful.Select(a => new AddressLine(a.Kind switch
        {
            LinkKind.Ethernet => a.IsSelfAssigned ? "Câble entre les deux PC" : "Câble",
            LinkKind.WiFi => "Wi-Fi",
            _ => a.Name,
        }, a.Address + port)).ToList();
        if (!lines.SequenceEqual(Addresses)) Addresses = lines;
    }

    public void OnFailed(PairingFailure failure)
    {
        // Le bureau d'accueil a peut-être déjà changé le code (trois échecs).
        string before = Code;
        Tick();
        Notice = failure switch
        {
            PairingFailure.WrongCode when Code != before => "Trois essais ont échoué : le code a été remplacé. Tapez le nouveau sur l'ancien PC.",
            PairingFailure.WrongCode => "Le code tapé sur l'ancien PC n'est pas le bon. Vérifiez les six chiffres.",
            PairingFailure.VersionMismatch => "L'ancien PC utilise une autre version de PC Switch. Copiez le même fichier sur les deux PC.",
            _ => Notice,
        };
    }

    public void OnRequested(PairingRequest request)
    {
        Notice = null;
        request.Withdrawn += () => _env.Ui.Post(() =>
        {
            if (Request != request) return;
            Request = null;
            Notice = "L'ancien PC a annulé sa demande.";
        });
        Request = request;
        if (request.IsAnswered) Request = null;
        else _env.Dialogs.CallAttention();
    }

    private async Task AcceptAsync()
    {
        if (Request is not { } request) return;
        _isAccepting = true;
        ((RelayCommand)RefuseCommand).Refresh();
        try
        {
            if (await Task.Run(() => _host.Accept(request))) return; // La suite s'affiche toute seule.
            Notice = "L'ancien PC n'attendait plus la réponse. Retapez le code sur l'ancien PC.";
            Request = null;
        }
        finally
        {
            _isAccepting = false;
        }
    }

    private void Refuse()
    {
        Request?.Refuse();
        Request = null;
        Notice = "Demande refusée. Si ce n'était pas votre PC, personne n'a pu entrer.";
    }

    public override void Dispose()
    {
        _host.Desk.CodeChanged -= OnCodeChanged;
        base.Dispose();
    }
}
