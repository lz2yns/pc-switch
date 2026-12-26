using System.Globalization;
using System.IO;
using System.Windows;
using PcSwitch.App.Services;
using PcSwitch.App.ViewModels;
using PcSwitch.Core;
using PcSwitch.Core.Extras;
using PcSwitch.Core.Platform;
using PcSwitch.Core.Scan;
using PcSwitch.Core.Software;
using PcSwitch.Core.Steam;
using PcSwitch.Network;

namespace PcSwitch.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        int code = Run(args, out string? copy);
        // La fenêtre est fermée et a rendu sa place : la copie posée sur le Bureau prend la suite, la clé peut être retirée.
        if (copy is not null) Relocation.Open(copy, args.Where(a => a != Trial.FromKey));
        return code;
    }

    private static int Run(string[] args, out string? copy)
    {
        copy = null;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = Fr.Culture;

        // Partie lancée avec les droits d'administrateur : pas de fenêtre, une seule tâche.
        if (args is [FirewallHelper.Argument, var pipe]) return FirewallHelper.Run(pipe, WindowsFirewallGate.CreateRules());
        if (args is [FirewallHelper.RemoveArgument])
        {
            WindowsFirewallGate.CreateRules().Remove();
            return 0;
        }

        var trial = Trial.Parse(args);
        IKnownFolders folders = trial is null ? new WindowsKnownFolders() : new FolderSetUnder(trial.Profile);
        var files = new SessionFiles(trial?.Work ?? Path.Combine(folders.FindOrCreate(KnownFolder.LocalAppData), "PC Switch"));

        using var instance = new SingleInstance(files.Folder);
        if (!instance.IsFirst) return 0;
        Log.Open(files.TechnicalLog);
        Log.Write($"--- PC Switch {typeof(Program).Assembly.GetName().Version?.ToString(3)}, Windows {Environment.OSVersion.Version} ---");

        // Après un redémarrage de Windows, la reprise n'attend pas de réponse.
        bool justCopied = args.Contains(Relocation.CopyArgument), resumes = args.Contains(RestartWithWindows.Argument);
        var place = justCopied || resumes ? ProgramPlace.ThisPc
            : trial is null ? Relocation.PlaceOf(Environment.ProcessPath!)
            : args.Contains(Trial.FromKey) ? ProgramPlace.Removable : ProgramPlace.ThisPc;
        using var relocation = new Relocation(Environment.ProcessPath!, place, () => folders.FindOrCreate(KnownFolder.Desktop));

        var app = new App();
        app.InitializeComponent();
        var dialogs = new WindowsDialogs();
        var ui = new WpfUi(app.Dispatcher);
        var software = PcSoftware.OfThisPc(files.Folder);
        var env = trial?.CreateEnvironment(files, folders, ui, dialogs, software, relocation, justCopied) ?? new AppEnvironment
        {
            PcName = Environment.MachineName,
            Files = files,
            Network = new WindowsNetworkView(),
            Folders = folders,
            Locations = SystemLocations.OfThisPc(folders),
            Ui = ui,
            Dialogs = dialogs,
            Firewall = new WindowsFirewallGate(),
            Steam = new WindowsSteam(),
            Wallpaper = new WindowsWallpaper(folders),
            Software = software,
            Installer = software,
            Relocation = relocation,
            JustCopied = justCopied,
            SystemDrive = Path.GetPathRoot(Environment.SystemDirectory),
        };

        using var sleep = env.Sleep;
        sleep.Start();
        var themes = new Themes(app.Resources) { Chosen = trial?.Dark };
        var main = new MainViewModel(env);
        var window = new MainWindow(main, themes);
        dialogs.Owner = window;
        trial?.Place(window);
        instance.Watch(() => ui.Post(window.BringToFront));
        window.Loaded += (_, _) => main.Start();
        int code = app.Run(window);
        main.Shutdown();
        copy = relocation.Copy;
        return code;
    }
}

/// <summary>
/// Essai sans risque sur un seul PC : « PC Switch.exe --essai dossier port [sombre|clair] [largeurxhauteur+x+y] [--cle] ».
/// Avec « --cle », le programme se comporte comme s'il était ouvert depuis une clé USB.
/// Les dossiers personnels sont remplacés par « dossier\profil », rien ne sort de ce PC et rien n'y est installé.
/// </summary>
internal sealed record Trial(string Folder, int Port)
{
    public const string FromKey = "--cle";

    public bool? Dark { get; private init; }
    private Rect? Bounds { get; init; }

    public string Profile => Path.Combine(Folder, "profil");
    public string Work => Path.Combine(Folder, "travail");

    public static Trial? Parse(string[] args)
    {
        if (args is not ["--essai", var folder, var portText, ..] || !int.TryParse(portText, out int port)) return null;
        var trial = new Trial(Path.GetFullPath(folder), port);
        foreach (string option in args.Skip(3))
        {
            if (option is "sombre" or "clair") trial = trial with { Dark = option == "sombre" };
            else if (option.Split('x', '+') is [var w, var h, var x, var y])
                trial = trial with { Bounds = new Rect(int.Parse(x, CultureInfo.InvariantCulture), int.Parse(y, CultureInfo.InvariantCulture), int.Parse(w, CultureInfo.InvariantCulture), int.Parse(h, CultureInfo.InvariantCulture)) };
        }
        return trial;
    }

    public AppEnvironment CreateEnvironment(SessionFiles files, IKnownFolders folders, IUi ui, IDialogs dialogs, PcSoftware software, IRelocation relocation, bool justCopied)
    {
        Directory.CreateDirectory(Profile);
        return new AppEnvironment
        {
            PcName = Path.GetFileName(Folder),
            Files = files,
            Network = new LoopbackNetworkView(Port, Port + 1),
            Folders = folders,
            Locations = new SystemLocations { ProgramSettings = [Path.Combine(Profile, "AppData")] },
            Ui = ui,
            Dialogs = dialogs,
            Firewall = new NoFirewall(),
            // Un faux Steam et un faux fond d'écran, à placer dans le profil d'essai : ceux de ce PC ne sont ni lus ni changés.
            Steam = new SteamInFolder(Path.Combine(Profile, "Steam")),
            Wallpaper = new WallpaperInFolder(Profile),
            Software = software,
            Installer = new NoInstall(software),
            Relocation = relocation,
            JustCopied = justCopied,
            SourceDrives = () => [],
            ReopenAfterRestart = _ => { },
        };
    }

    public void Place(Window window)
    {
        if (Bounds is not { } b) return;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        (window.Left, window.Top, window.Width, window.Height) = (b.X, b.Y, b.Width, b.Height);
    }
}

/// <summary>Pendant un essai, les logiciels de ce PC sont reconnus mais rien n'est installé.</summary>
internal sealed class NoInstall(ISoftwareInstaller real) : ISoftwareInstaller
{
    public Task<bool> IsAvailableAsync(CancellationToken ct) => real.IsAvailableAsync(ct);
    public Task<InstalledSoftware> FindInstalledAsync(CancellationToken ct) => real.FindInstalledAsync(ct);
    public bool HasInternet() => real.HasInternet();
    public Task<InstallResult> InstallAsync(SoftwareEntry software, CancellationToken ct) => Task.FromResult(new InstallResult(InstallOutcome.Cancelled));
}
