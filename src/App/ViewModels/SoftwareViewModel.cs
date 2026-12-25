using System.Windows.Input;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Core.Report;
using PcSwitch.Core.Software;

namespace PcSwitch.App.ViewModels;

public enum InstallState { Idle, Waiting, Installing, Done, Failed }

public sealed class SoftwareRow(SoftwareEntry entry, Action changed) : ObservableObject
{
    private bool _isChecked = true, _canCheck = true;
    private InstallState _state;
    private InstallResult? _result;

    public SoftwareEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public override string ToString() => Name;
    public string? Publisher => Entry.Publisher;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (Set(ref _isChecked, value)) changed();
        }
    }

    public bool CanCheck
    {
        get => _canCheck;
        internal set => Set(ref _canCheck, value);
    }

    public InstallState State
    {
        get => _state;
        internal set
        {
            if (Set(ref _state, value)) Raise(nameof(StateText), nameof(IsInstalling));
        }
    }

    public bool IsInstalling => State == InstallState.Installing;

    public InstallResult? Result
    {
        get => _result;
        internal set
        {
            _result = value;
            State = value switch { null => InstallState.Idle, { IsSuccess: true } => InstallState.Done, _ => InstallState.Failed };
            Raise(nameof(Result), nameof(StateText));
        }
    }

    public string StateText => State switch
    {
        InstallState.Waiting => "En attente",
        InstallState.Installing => "Installation…",
        _ => SoftwareTexts.Describe(Result),
    };
}

/// <summary>Un logiciel que l'utilisateur devra installer lui-même.</summary>
public sealed class ByHandRow(SoftwareEntry entry, Action<string> open) : ObservableObject
{
    private bool _isInstalled;

    public SoftwareEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public override string ToString() => Name;
    public string? Publisher => Entry.Publisher;

    /// <summary>Ouvre sa page dans le Microsoft Store. Null s'il n'en vient pas.</summary>
    public ICommand? StoreCommand { get; } = entry.StoreFamily is { } family ? new RelayCommand(() => open("ms-windows-store://pdp/?PFN=" + family)) : null;

    public bool IsInstalled { get => _isInstalled; internal set => Set(ref _isInstalled, value); }
}

/// <summary>Écran 5, sur le nouveau PC : réinstaller les logiciels de l'ancien.</summary>
public sealed class SoftwareViewModel : PageViewModel
{
    /// <summary>« Programme d'installation d'application » : le composant de Windows qui installe les logiciels tout seul.</summary>
    private const string InstallerPage = "ms-windows-store://pdp/?productid=9NBLGGH4NNS1";

    private readonly AppEnvironment _env;
    private readonly Action<IReadOnlyList<SoftwareLine>> _done;
    private readonly CancellationTokenSource _closing = new();
    private readonly AsyncCommand _install;
    private CancellationTokenSource? _waiting;
    private bool _isChecking = true, _isAvailable = true, _isInstalling, _isOffline, _isLooking, _stopAsked, _isDone;
    private long _stopAskedAt;
    private int _finished, _planned;
    private string? _reminder;

    public SoftwareViewModel(AppEnvironment env, IReadOnlyList<SoftwareEntry> software, Action<IReadOnlyList<SoftwareLine>> done)
    {
        _env = env;
        _done = done;
        Rows = [.. software.Where(s => s.WingetId is not null).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).Select(s => new SoftwareRow(s, Changed))];
        ByHand = [.. software.Where(s => s.WingetId is null).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).Select(s => new ByHandRow(s, env.Dialogs.Open))];
        _install = new AsyncCommand(InstallAsync, () => IsAvailable && !IsInstalling && !IsChecking && Rows.Any(IsPlanned));
        StopCommand = new RelayCommand(Stop, () => IsInstalling && (!StopAsked || Environment.TickCount64 - _stopAskedAt >= LeaveAfter.TotalMilliseconds));
        ContinueCommand = new RelayCommand(Continue, () => !IsInstalling && !_isDone);
        CheckAllCommand = new RelayCommand(() => SetAll(true), () => !IsInstalling);
        UncheckAllCommand = new RelayCommand(() => SetAll(false), () => !IsInstalling);
        OpenStoreCommand = new RelayCommand(() => env.Dialogs.Open(InstallerPage));
        CheckAgainCommand = new RelayCommand(Check, () => !IsChecking);
        Own(env.Ui.Every(TimeSpan.FromSeconds(3), Look));
        Look();
        Check();
    }

    public IReadOnlyList<SoftwareRow> Rows { get; }

    /// <summary>Introuvables pour l'installation automatique.</summary>
    public IReadOnlyList<ByHandRow> ByHand { get; }

    public ICommand InstallCommand => _install;
    public ICommand StopCommand { get; }
    public ICommand ContinueCommand { get; }
    public ICommand CheckAllCommand { get; }
    public ICommand UncheckAllCommand { get; }
    public ICommand OpenStoreCommand { get; }
    public ICommand CheckAgainCommand { get; }

    /// <summary>Délai avant de proposer de ne plus attendre une installation qui n'en finit pas.</summary>
    internal TimeSpan LeaveAfter { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>Rappel affiché en haut, par exemple s'il reste des fichiers en erreur à réessayer.</summary>
    public string? Reminder { get => _reminder; set => Set(ref _reminder, value); }

    public bool HasRows => Rows.Count > 0;
    public bool HasByHand => ByHand.Count > 0;

    public string Lead => HasRows
        ? "Voici ceux de l'ancien PC. PC Switch télécharge et installe ceux que vous cochez, depuis leur source officielle."
        : "Voici ceux de l'ancien PC. PC Switch ne peut pas les installer à votre place, mais la liste vous aidera à ne rien oublier.";

    public bool IsChecking { get => _isChecking; private set { if (Set(ref _isChecking, value)) Changed(); } }

    /// <summary>L'installation automatique existe sur ce PC (elle fait partie de Windows 10 et 11 à jour).</summary>
    public bool IsAvailable { get => _isAvailable; private set { if (Set(ref _isAvailable, value)) Changed(); } }

    /// <summary>Il manque ce qu'il faut pour installer, alors que des logiciels l'attendent.</summary>
    public bool NeedsInstaller => !IsAvailable && HasRows;

    public bool IsInstalling { get => _isInstalling; private set { if (Set(ref _isInstalling, value)) Changed(); } }

    public bool StopAsked { get => _stopAsked; private set { if (Set(ref _stopAsked, value)) Changed(); } }

    /// <summary>Pas d'Internet, d'après Windows. Il peut se tromper : l'installation reste possible.</summary>
    public bool IsOffline { get => _isOffline; private set => Set(ref _isOffline, value); }

    public double Fraction => _planned == 0 ? 0 : (double)_finished / _planned;

    /// <summary>Il reste quelque chose à installer : c'est alors l'action principale de la page.</summary>
    public bool CanInstall => IsAvailable && (IsChecking ? HasRows : Rows.Any(IsPlanned));

    public string ProgressText => !IsAvailable || !HasRows ? "" : IsChecking ? "Un instant, PC Switch regarde ce qui est déjà installé…"
        : IsInstalling ? StopAsked ? "Arrêt après le logiciel en cours…" : $"{Fr.Number(Math.Min(_finished + 1, _planned))} sur {Fr.Number(_planned)}"
        : Rows.Count(IsPlanned) is var n and > 0 ? Fr.Count(n, "logiciel à installer", "logiciels à installer") : "";

    public string InstallText => Rows.Any(r => r.State == InstallState.Failed) && !Rows.Any(r => r.State == InstallState.Idle && r.IsChecked) ? "Réessayer les échecs" : "Installer la sélection";
    public string StopText => StopAsked ? "Ne plus attendre" : "Arrêter";
    public string ContinueText => !HasRows || Rows.Any(r => r.Result is not null && r.Result.Outcome != InstallOutcome.AlreadyInstalled) ? "Voir le bilan" : "Passer cette étape";

    private static bool IsPlanned(SoftwareRow row) => row is { IsChecked: true, CanCheck: true, State: InstallState.Idle or InstallState.Failed };

    private void Changed()
    {
        Raise(nameof(ProgressText), nameof(Fraction), nameof(InstallText), nameof(StopText), nameof(ContinueText), nameof(CanInstall), nameof(NeedsInstaller));
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        _install.Refresh();
        foreach (var command in new[] { StopCommand, ContinueCommand, CheckAllCommand, UncheckAllCommand, CheckAgainCommand }) ((RelayCommand)command).Refresh();
    }

    private void SetAll(bool value)
    {
        foreach (var row in Rows.Where(r => r.CanCheck)) row.IsChecked = value;
    }

    /// <summary>Regarde régulièrement si Internet est là, et si le bouton « Ne plus attendre » peut servir.</summary>
    private async void Look()
    {
        if (StopAsked) ((RelayCommand)StopCommand).Refresh();
        if (_isLooking || !HasRows) return;
        _isLooking = true;
        bool online = await Task.Run(_env.Installer.HasInternet);
        _isLooking = false;
        IsOffline = !online;
    }

    private async void Check()
    {
        IsChecking = true;
        try
        {
            bool available = await _env.Installer.IsAvailableAsync(_closing.Token);
            var installed = await _env.Installer.FindInstalledAsync(_closing.Token);
            foreach (var row in Rows)
            {
                bool there = installed.Has(row.Entry);
                row.CanCheck = available && !there;
                row.IsChecked = available && !there;
                if (there) row.Result = new InstallResult(InstallOutcome.AlreadyInstalled);
            }
            foreach (var row in ByHand) row.IsInstalled = installed.Has(row.Entry);
            IsAvailable = available;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsChecking = false;
        }
    }

    private async Task InstallAsync()
    {
        var planned = Rows.Where(IsPlanned).ToList();
        (_finished, _planned) = (0, planned.Count);
        foreach (var row in planned)
        {
            row.CanCheck = false;
            row.State = InstallState.Waiting;
        }
        StopAsked = false;
        IsInstalling = true;
        using var awake = _env.KeepAwake();
        try
        {
            foreach (var row in planned)
            {
                if (StopAsked)
                {
                    row.Result = null;
                    row.CanCheck = true;
                    continue;
                }
                row.State = InstallState.Installing;
                Changed();
                using (_waiting = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token)) row.Result = await _env.Installer.InstallAsync(row.Entry, _waiting.Token);
                row.CanCheck = !row.Result.IsSuccess;
                _finished++;
            }
        }
        finally
        {
            _waiting = null;
            IsInstalling = false;
        }
        _env.Dialogs.CallAttention();
    }

    /// <summary>
    /// Premier clic : le logiciel en cours se termine, les suivants attendent. Ensuite, si une installation n'en finit pas,
    /// un second clic arrête de l'attendre. Elle n'est jamais coupée au milieu.
    /// </summary>
    private void Stop()
    {
        if (StopAsked)
        {
            _waiting?.Cancel();
            return;
        }
        _stopAskedAt = Environment.TickCount64;
        StopAsked = true;
    }

    private void Continue()
    {
        _isDone = true;
        RefreshCommands();
        _done([
            .. Rows.Select(r => SoftwareTexts.Line(r.Entry, r.Result)),
            .. ByHand.Select(r => SoftwareTexts.Line(r.Entry, r.IsInstalled ? new InstallResult(InstallOutcome.AlreadyInstalled) : null)),
        ]);
    }

    public override void Dispose()
    {
        _closing.Cancel();
        base.Dispose();
    }
}
