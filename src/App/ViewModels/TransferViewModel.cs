using System.Windows.Input;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.IO;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

/// <summary>Le transfert vu d'un des deux PC. L'écran est le même des deux côtés.</summary>
public interface ITransferSide
{
    TransferPhase Phase { get; }
    TransferSnapshot Progress { get; }
    bool IsConnected { get; }
    LinkKind Link { get; }

    /// <summary>Le nouveau PC a oublié l'association : il faut la refaire.</summary>
    bool NeedsNewCode => false;

    /// <summary>Un clic sur Pause ou Reprendre peut-il être obéi maintenant ?</summary>
    bool CanCommand { get; }
    void Pause();
    void Resume();
}

public sealed class NewPcSide(NewPcSession session) : ITransferSide
{
    public TransferPhase Phase => session.Phase;
    public TransferSnapshot Progress => session.Progress;
    public bool IsConnected => session.IsConnected;
    public LinkKind Link => session.Peer?.Link ?? LinkKind.Unknown;
    public bool CanCommand => true;
    public void Pause() => session.Pause();
    public void Resume() => session.Resume();
}

public sealed class OldPcSide(OldPcSession session) : ITransferSide
{
    public TransferPhase Phase => session.Status?.Phase ?? TransferPhase.WaitingForChoice;
    public TransferSnapshot Progress => session.Status?.Progress ?? new TransferSnapshot();
    public bool IsConnected => session.IsConnected;
    public LinkKind Link => session.Path?.Kind ?? LinkKind.Unknown;
    public bool NeedsNewCode => session.NeedsNewCode;
    public bool CanCommand => session.IsConnected;
    public void Pause() => session.Ask(CommandKind.Pause);
    public void Resume() => session.Ask(CommandKind.Resume);
}

/// <summary>Conseils affichés quand une coupure dure.</summary>
public sealed class CutAdvice(Func<long> clock)
{
    /// <summary>Une coupure plus courte que cela se répare toute seule : inutile d'inquiéter.</summary>
    private const int ExplainAfterMs = 12_000;

    private long _since;

    /// <returns>Le conseil à afficher, ou null si tout va bien ou si la coupure est toute récente.</returns>
    public string? Look(bool isConnected, bool needsNewCode)
    {
        long now = clock();
        if (isConnected) _since = 0;
        else if (_since == 0) _since = now;
        if (_since == 0 || now - _since <= ExplainAfterMs) return null;
        return needsNewCode
            ? "Le nouveau PC affiche un nouveau code : il a oublié cette association. Arrêtez tout ici, puis associez de nouveau les deux PC. Les fichiers déjà copiés seront reconnus et ne seront pas recopiés."
            : "Vérifiez que l'autre PC est allumé et ne dort pas, que PC Switch y est ouvert, et que le Wi-Fi ou le câble est bien branché. Si l'un des deux PC utilise un VPN, coupez-le.";
    }
}

/// <summary>Écran 4 : où en est le transfert.</summary>
public sealed class TransferViewModel : PageViewModel
{
    private static readonly TimeSpan RemindSleepFor = TimeSpan.FromMinutes(10);

    private readonly CutAdvice _advice;
    private readonly AppEnvironment _env;
    private readonly ITransferSide _side;
    private readonly BandViewModel _band;
    private readonly PcRole _role;
    private readonly RelayCommand _pause, _resume;
    private TransferPhase _phase;
    private TransferSnapshot _progress = new();
    private PowerState _power;
    private bool _isConnected;
    private TimeSpan? _slept;

    /// <param name="hasGames">Des jeux Steam sont copiés : Steam doit rester fermé sur ce PC.</param>
    public TransferViewModel(AppEnvironment env, ITransferSide side, BandViewModel band, PcRole role, ICommand stop, bool hasGames = false)
    {
        _env = env;
        _advice = new CutAdvice(env.Clock);
        _side = side;
        _band = band;
        _role = role;
        StopCommand = stop;
        _pause = new RelayCommand(() => { _side.Pause(); Refresh(); }, () => _side.CanCommand && _phase is TransferPhase.Copying or TransferPhase.Checking);
        _resume = new RelayCommand(() => { _side.Resume(); Refresh(); }, () => _side.CanCommand);
        if (hasGames) Steam = Own(new SteamWatch(env, "Laissez-le fermé jusqu'à la fin, sinon vos jeux risquent d'être mal copiés."));
        Refresh();
        Own(env.Ui.Every(TimeSpan.FromMilliseconds(500), Refresh));
    }

    public override bool WantsLargeBand => true;

    public ICommand PauseCommand => _pause;
    public ICommand ResumeCommand => _resume;
    public ICommand StopCommand { get; }
    public SteamWatch? Steam { get; }

    public TransferPhase Phase => _phase;
    public bool IsOld => _role == PcRole.Old;
    public bool IsCut => !_isConnected && _phase is not (TransferPhase.Paused or TransferPhase.DiskFull or TransferPhase.DestinationLost);
    public bool IsPaused => _phase is TransferPhase.Paused or TransferPhase.DiskFull or TransferPhase.DestinationLost;
    public bool IsPausing => _phase == TransferPhase.Pausing;
    public bool ShowsPause => !IsPaused;
    public bool IsPreparing => _phase is TransferPhase.WaitingForChoice or TransferPhase.ReceivingList;
    public bool HasFigures => !IsPreparing && _progress.Files > 0;
    public bool IsMoving => _isConnected && _phase is TransferPhase.Copying or TransferPhase.Checking;

    /// <summary>La liaison ne reviendra pas : le nouveau PC a oublié l'association.</summary>
    public bool MustPairAgain => HelpText is not null && _side.NeedsNewCode;

    public string Title => MustPairAgain ? "L'association est à refaire" : IsCut && _phase != TransferPhase.WaitingForChoice ? "La liaison est coupée" : _phase switch
    {
        TransferPhase.WaitingForChoice when !_isConnected => "Reconnexion à l'autre PC…",
        TransferPhase.WaitingForChoice or TransferPhase.ReceivingList => "Préparation du transfert",
        TransferPhase.Checking => "Reprise du transfert",
        TransferPhase.Pausing => "Mise en pause…",
        TransferPhase.Paused => "Transfert en pause",
        TransferPhase.DiskFull => "Le disque du nouveau PC est plein",
        TransferPhase.DestinationLost => "Un disque du nouveau PC ne répond plus",
        _ => "Transfert en cours",
    };

    public string Lead => MustPairAgain ? "Rien n'est perdu. Ce qui est déjà copié reste sur le nouveau PC." : IsCut && _phase != TransferPhase.WaitingForChoice ? "Rien n'est perdu. Le transfert reprendra tout seul dès que les deux PC se retrouveront." : _phase switch
    {
        TransferPhase.WaitingForChoice => "Un instant, les deux PC se mettent d'accord.",
        TransferPhase.ReceivingList => "L'ancien PC envoie la liste de vos fichiers.",
        TransferPhase.Checking when _progress.FilesToCheck > 0 => $"PC Switch vérifie ce qui a déjà été copié, puis continue : {Fr.Number(_progress.CheckedFiles)} sur {Fr.Files(_progress.FilesToCheck)}.",
        TransferPhase.Checking => "PC Switch vérifie ce qui a déjà été copié, puis continue.",
        TransferPhase.Pausing => "Les fichiers commencés se terminent.",
        TransferPhase.Paused => "Rien n'est perdu. Reprenez quand vous voulez, même après avoir éteint les PC.",
        TransferPhase.DiskFull => "Rien n'est perdu. Libérez de la place sur le nouveau PC (videz la corbeille, par exemple), puis cliquez sur Reprendre.",
        TransferPhase.DestinationLost => "Rien n'est perdu. Rebranchez le disque sur le nouveau PC, puis cliquez sur Reprendre.",
        _ => "Vous pouvez laisser les deux PC travailler seuls.",
    };

    /// <summary>Conseils affichés quand la coupure dure.</summary>
    public string? HelpText { get; private set; }

    /// <summary>La coupure venait d'ici : ce PC s'est endormi. À dire, sinon elle paraît inexplicable et recommence.</summary>
    public string? SleptText => _slept is { } slept && !IsPaused
        ? $"Ce PC s'est endormi pendant {Fr.Duration(slept)}, et la liaison s'est coupée. Branchez-le au secteur et laissez l'écran ouvert jusqu'à la fin."
        : null;

    public string CopiedText => HasFigures ? $"{Fr.Size(_progress.DoneBytes)} copiés sur {Fr.Size(_progress.Bytes)}" : "";
    public string FilesText => HasFigures ? $"{Fr.Number(_progress.DoneFiles)} sur {Fr.Files(_progress.Files)}" : "";

    public string TimeLeftText => !HasFigures || IsPaused || IsCut || IsPausing ? "" : _progress.SecondsLeft is { } s
        ? (s < 60 ? "Plus que quelques instants" : "Encore environ " + Fr.Duration(TimeSpan.FromSeconds(s)))
        : "Calcul du temps restant…";

    public string SpeedText => IsMoving && _progress.BytesPerSecond > 1024 ? Fr.Speed(_progress.BytesPerSecond) : "";
    public string CurrentName => IsMoving && _progress.CurrentFile is { } file ? LongPath.NameOf(file) : "";
    public string CurrentFolder => IsMoving && _progress.CurrentFile is { } file ? LongPath.DirectoryOf(file) : "";

    public string? TroubleText => _progress.FailedFiles > 0
        ? $"{Fr.Count(_progress.FailedFiles, "fichier n'a pas pu être copié", "fichiers n'ont pas pu être copiés")} pour l'instant. Vous pourrez réessayer à la fin."
        : null;

    public bool OnBattery => _power.OnBattery && !IsPaused;

    /// <summary>« Laissez l'écran ouvert » ne concerne que les portables.</summary>
    public bool IsLaptop => _power.HasBattery && !IsPaused;

    public string? CableText => _isConnected && _side.Link == LinkKind.WiFi
        ? "Vous êtes en Wi-Fi. Un câble réseau branché entre les deux PC irait bien plus vite. Vous pouvez le brancher maintenant : PC Switch l'utilisera tout seul."
        : null;

    public void Refresh()
    {
        _phase = _side.Phase;
        _progress = _side.Progress;
        _isConnected = _side.IsConnected;
        _power = _env.Power();
        HelpText = _advice.Look(_isConnected, _side.NeedsNewCode);
        _slept = _env.Sleep.Recent(RemindSleepFor);
        _band.Fraction = IsPreparing ? 0 : _progress.Fraction;
        _band.IsMoving = IsMoving || (_isConnected && IsPreparing);
        RaiseAll();
        _pause.Refresh();
        _resume.Refresh();
    }
}
