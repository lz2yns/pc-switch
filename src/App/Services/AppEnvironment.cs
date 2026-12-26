using PcSwitch.Core.Engine;
using PcSwitch.Core.Extras;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Platform;
using PcSwitch.Core.Scan;
using PcSwitch.Core.Software;
using PcSwitch.Core.Steam;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.Services;

/// <summary>Le fil d'exécution de l'interface : les nouvelles du réseau y sont ramenées avant d'être affichées.</summary>
public interface IUi
{
    void Post(Action action);

    /// <summary>Appelle régulièrement cette action, jusqu'à ce qu'on libère le résultat.</summary>
    IDisposable Every(TimeSpan interval, Action tick);
}

/// <summary>Ce que l'application demande à Windows d'afficher.</summary>
public interface IDialogs
{
    string? PickFolder(string title);
    string? PickReportFile(string suggestedName);

    /// <summary>Ouvre un fichier, un dossier ou une adresse avec le programme habituel.</summary>
    void Open(string target);

    /// <summary>Attire l'attention si la fenêtre est cachée derrière une autre.</summary>
    void CallAttention();
}

/// <summary>Le passage dans la protection réseau de Windows, nécessaire sur le nouveau PC.</summary>
public interface IFirewallGate
{
    FirewallStatus Check();

    /// <summary>Demande l'accord de Windows. Faux si l'utilisateur refuse.</summary>
    Task<bool> OpenAsync();

    /// <summary>Un transfert est en cours : si l'application s'arrête, garder le passage pour la reprise.</summary>
    void KeepIfInterrupted(bool keep);

    bool IsOpenedByUs { get; }

    /// <summary>Referme le passage. Faux si Windows doit redonner son accord (après un redémarrage).</summary>
    Task<bool> CloseAsync();

    /// <summary>Referme un passage resté ouvert, en redemandant l'accord de Windows.</summary>
    Task<bool> CloseLeftoverAsync();
}

/// <summary>Alimentation de ce PC.</summary>
public readonly record struct PowerState(bool HasBattery, bool OnBattery);

/// <summary>
/// Tout ce que l'application utilise de ce PC. Une seule instance réelle ; les essais en fabriquent d'autres,
/// pour faire tourner un « ancien » et un « nouveau » PC sur la même machine sans toucher à ses vrais dossiers.
/// </summary>
public sealed class AppEnvironment
{
    public required string PcName { get; init; }
    public required SessionFiles Files { get; init; }
    public required INetworkView Network { get; init; }
    public required IKnownFolders Folders { get; init; }
    public required SystemLocations Locations { get; init; }
    public required IUi Ui { get; init; }
    public required IDialogs Dialogs { get; init; }
    public required IFirewallGate Firewall { get; init; }
    public required ISteam Steam { get; init; }
    public required IWallpaper Wallpaper { get; init; }

    /// <summary>Les veilles récentes de ce PC.</summary>
    public SleepWatch Sleep { get; init; } = new();

    /// <summary>Millisecondes écoulées, veille comprise ; remplacé dans les tests.</summary>
    public Func<long> Clock { get; init; } = () => Environment.TickCount64;

    /// <summary>Logiciels de ce PC : la liste quand c'est l'ancien, l'installation quand c'est le nouveau.</summary>
    public required ISoftwareLister Software { get; init; }
    public required ISoftwareInstaller Installer { get; init; }

    /// <summary>D'où PC Switch a été ouvert, et de quoi le poser sur ce PC. Null si la question ne se pose pas.</summary>
    public IRelocation? Relocation { get; init; }

    /// <summary>PC Switch vient d'être copié depuis une clé, qui peut maintenant être retirée.</summary>
    public bool JustCopied { get; init; }

    /// <summary>Disque de Windows, où chercher les dossiers oubliés. Null pendant les essais.</summary>
    public string? SystemDrive { get; init; }
    public Func<IReadOnlyList<LocalDrive>> SourceDrives { get; init; } = DriveList.Fixed;
    public Func<IReadOnlyList<LocalDrive>> DestinationDrives { get; init; } = DriveList.Fixed;
    public Func<PowerState> Power { get; init; } = PowerStatus.Read;
    public Func<IDisposable> KeepAwake { get; init; } = () => new KeepAwake("Transfert PC Switch en cours");

    /// <summary>Faut-il que Windows rouvre l'application après un redémarrage automatique ?</summary>
    public Action<bool> ReopenAfterRestart { get; init; } = wanted =>
    {
        if (wanted) RestartWithWindows.Enable();
        else RestartWithWindows.Disable();
    };

    public TransferOptions Options { get; init; } = new();
    public SessionTimings Timings { get; init; } = new();

    public DestinationPlanner CreatePlanner() => new(Folders) { ReadDrives = DestinationDrives, SteamLibraries = () => Steam.Find()?.Libraries ?? [] };

    public ExtrasBuilder CreateExtras() => new(Files.Extras, Folders, Wallpaper, Software);
}
