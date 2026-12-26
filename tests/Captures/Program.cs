using System.Globalization;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PcSwitch.App;
using PcSwitch.App.Controls;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.App.ViewModels;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Report;
using PcSwitch.Core.Scan;
using PcSwitch.Core.Software;
using PcSwitch.Core.Steam;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.Captures;

/// <summary>
/// Enregistre chaque écran en image, dans les deux thèmes, pour les relire sans refaire tout le parcours.
/// Usage : PcSwitch.Captures &lt;dossier&gt; [clair|sombre] [largeurxhauteur] [début du nom…]
/// </summary>
internal static class Program
{
    private const long Go = 1L << 30;

    private static readonly RelayCommand Idle = new(() => { });
    private static string _output = "", _work = "";
    private static Themes _themes = null!;
    private static WpfUi _ui = null!;
    private static Size _size = new(1080, 740);
    private static bool _dark;
    private static string[] _only = [];
    private static int _port = 21600;

    [STAThread]
    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = Fr.Culture;
        _output = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(_output);
        foreach (string arg in args.Skip(1))
        {
            if (arg is "clair" or "sombre") _dark = arg == "sombre";
            else if (arg.Split('x') is [var w, var h] && int.TryParse(w, out int width) && int.TryParse(h, out int height)) _size = new Size(width, height);
            else _only = [.. _only, arg];
        }
        _port = 21600 + Environment.ProcessId % 400 * 20;
        _work = Path.Combine(Path.GetTempPath(), "pcs-captures-" + Environment.ProcessId);
        Motion.ForceStill = true;

        var app = new App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        _ui = new WpfUi(app.Dispatcher);
        _themes = new Themes(app.Resources) { Chosen = _dark };
        app.Startup += async (_, _) =>
        {
            int code = 0;
            try
            {
                await RunAsync();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                code = 1;
            }
            app.Shutdown(code);
        };
        int result = app.Run();
        if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
        return result;
    }

    // ---- Prise de vue ----

    private static bool Wanted(string name) => _only.Length == 0 || _only.Any(o => name.StartsWith(o, StringComparison.OrdinalIgnoreCase));

    private static MainViewModel NewWindow(AppEnvironment env, out MainWindow window)
    {
        var main = new MainViewModel(env);
        window = new MainWindow(main, _themes) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 100, Width = _size.Width, Height = _size.Height, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        return main;
    }

    private static async Task ShootAsync(Window window, string name, double scroll = 0)
    {
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        if (scroll > 0 && FindScroller(window) is { } scroller)
        {
            scroller.ScrollToVerticalOffset(scroll);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        }
        var root = (FrameworkElement)window.Content;
        int width = (int)Math.Ceiling(root.ActualWidth), height = (int)Math.Ceiling(root.ActualHeight);
        var picture = new DrawingVisual();
        using (var dc = picture.RenderOpen())
        {
            dc.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
            dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, width, height) }, null, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(picture);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } };
        string file = Path.Combine(_output, name + (_dark ? "-sombre" : "") + ".png");
        using (var stream = File.Create(file)) png.Save(stream);
        Console.WriteLine($"{Path.GetFileName(file)} {width}x{height}");
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer { IsVisible: true, ScrollableHeight: > 0 } found) return found;
            if (FindScroller(child) is { } inside) return inside;
        }
        return null;
    }

    /// <summary>Une page toute faite, dans une fenêtre neuve.</summary>
    private static async Task PageAsync(string name, PcRole role, Func<AppEnvironment, MainViewModel, PageViewModel> create, LinkState state = LinkState.Connected, LinkKind kind = LinkKind.Ethernet,
        Question? question = null, PowerState power = default, double scroll = 0, double fraction = 0, FakeInstaller? software = null, bool steamIsOpen = false, Func<PageViewModel, bool>? ready = null)
    {
        if (!Wanted(name)) return;
        var env = Env.Create(Path.Combine(_work, name), role == PcRole.Old ? "PC-SALON" : "PC-NEUF", new LoopbackNetworkView(0, 0), _ui, power: power, software: software);
        if (steamIsOpen) OpenSteam(env, true);
        var main = NewWindow(env, out var window);
        main.Band.Begin(role, env.PcName, role == PcRole.Old ? "PC-NEUF" : "PC-SALON");
        main.Band.Update(state, kind, null);
        main.Band.Fraction = fraction;
        main.Show(create(env, main));
        if (question is not null) _ = main.AskAsync(question);
        if (ready is not null && !await UntilAsync(() => ready(main.Page))) throw new TimeoutException(name);
        await ShootAsync(window, name, scroll);
        window.Hide();
        main.Page.Dispose();
    }

    /// <summary>PC Switch ouvert depuis une clé, sur un PC sans place libre.</summary>
    private sealed class NoRoom : IRelocation
    {
        public ProgramPlace Place => ProgramPlace.Removable;
        public Task CopyAsync() => Task.FromException(new IOException("plein", unchecked((int)0x80070070)));
    }

    /// <summary>Un faux Steam dans le dossier d'essai, ouvert ou fermé.</summary>
    private static void OpenSteam(AppEnvironment env, bool isRunning, params string[] games)
    {
        var steam = (SteamInFolder)env.Steam;
        string library = Path.Combine(Path.GetDirectoryName(env.Files.Folder)!, "Steam", "steamapps");
        Directory.CreateDirectory(library);
        for (int i = 0; i < games.Length; i++)
        {
            Directory.CreateDirectory(Path.Combine(library, "common", games[i]));
            File.WriteAllText(Path.Combine(library, "common", games[i], "jeu.exe"), "jeu");
            File.WriteAllText(Path.Combine(library, $"appmanifest_{i + 1}0.acf"), $"\"AppState\" {{ \"appid\" \"{i + 1}0\" \"name\" \"{games[i]}\" \"installdir\" \"{games[i]}\" }}");
        }
        steam.IsRunning = isRunning;
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, int seconds = 20)
    {
        for (int i = 0; i < seconds * 20; i++)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return false;
    }

    // ---- Les écrans ----

    private static async Task RunAsync()
    {
        if (Wanted("1-accueil"))
        {
            _ = NewWindow(Env.Create(Path.Combine(_work, "accueil"), "PC", new LoopbackNetworkView(0, 0), _ui), out var window);
            await ShootAsync(window, "1-accueil");
            window.Hide();
        }

        var noRoom = new FromKeyViewModel(new NoRoom(), () => { }, () => { });
        await PageAsync("1-cle", PcRole.New, (_, _) => new FromKeyViewModel(new NoRoom(), () => { }, () => { }));
        await PageAsync("1-cle-echec", PcRole.New, (_, _) => { noRoom.CopyCommand.Execute(null); return noRoom; }, ready: _ => noRoom.Problem is not null);
        await PageAsync("1-accueil-copie", PcRole.New, (_, _) => new WelcomeViewModel(_ => { }) { CanRemoveKey = true });
        await PageAsync("1-accueil-cle", PcRole.New, (_, _) => new WelcomeViewModel(_ => { }) { KeepKey = "Laissez la clé USB (ou le disque externe) sur ce PC jusqu'à la fin du transfert." });
        await PageAsync("2-parefeu", PcRole.New, (env, _) => new FirewallViewModel(env, FirewallStatus.NeedsRule, () => { }, () => { }), LinkState.Waiting);
        await PageAsync("2-parefeu-bloque", PcRole.New, (env, _) => new FirewallViewModel(env, FirewallStatus.BlocksEverything, () => { }, () => { }), LinkState.Waiting);
        if (Wanted("2-code") || Wanted("2-associer") || Wanted("3-choix") || _only.Any(o => o.StartsWith("3-choix", StringComparison.Ordinal))) await RealPairAsync();
        await PageAsync("3-attente", PcRole.New, (env, _) => new WaitViewModel(env, Idle));
        await PageAsync("3-attente-steam-absent", PcRole.New, (env, _) => new WaitViewModel(env, Idle) { OldPcHasGames = true }, ready: p => ((WaitViewModel)p).NeedsSteam);
        await PageAsync("3-attente-steam-ouvert", PcRole.New, (env, _) => new WaitViewModel(env, Idle) { OldPcHasGames = true, IsConnected = false }, steamIsOpen: true, ready: p => ((WaitViewModel)p).SteamIsOpen);
        await TransferAsync();
        await SoftwareAsync();
        await SummaryAsync();
        await PageAsync("7-panne", PcRole.New, (_, _) => new TroubleViewModel("PC Switch n'arrive pas à démarrer ici", "Un autre programme gêne peut-être, ou le disque est plein. Fermez les autres programmes, libérez un peu de place, puis réessayez.", "Réessayer", () => { }, () => { }), LinkState.Waiting);
        await PageAsync("7-fin", PcRole.New, (env, main) => new EndViewModel(env, main, PcRole.New, completed: true, passageOpen: true), LinkState.Done, fraction: 1);
        await PageAsync("7-fin-ancien", PcRole.Old, (env, main) => new EndViewModel(env, main, PcRole.Old, completed: true, passageOpen: false), LinkState.Done, fraction: 1);
    }

    private static async Task TransferAsync()
    {
        var progress = new TransferSnapshot
        {
            Files = 148_230, Bytes = 396 * Go, DoneFiles = 61_408, DoneBytes = 171 * Go, CopiedFiles = 61_398, FailedFiles = 0, BytesPerSecond = 108_400_000, SecondsLeft = 2 * 3600 + 700,
            CurrentFile = @"Vacances 2023\Bretagne\Plage de Trestraou\DJI_0457 – coucher de soleil.mp4", Lanes = 4,
        };
        Task Shoot(string name, PcRole role, FrozenSide side, PowerState power = default, Question? question = null, LinkState state = LinkState.Connected) =>
            PageAsync(name, role, (env, main) => new TransferViewModel(env, side, main.Band, role, Idle), state, side.Link, question, power);

        await Shoot("4-transfert", PcRole.New, new FrozenSide { Progress = progress });
        await Shoot("4-transfert-ancien-wifi", PcRole.Old, new FrozenSide { Progress = progress with { FailedFiles = 3, BytesPerSecond = 31_000_000, SecondsLeft = 38 * 60 }, Link = LinkKind.WiFi }, new PowerState(true, true));
        await PageAsync("4-transfert-steam", PcRole.New, (env, main) => new TransferViewModel(env, new FrozenSide { Progress = progress }, main.Band, PcRole.New, Idle, hasGames: true), steamIsOpen: true, ready: p => ((TransferViewModel)p).Steam!.Text is not null);
        await Shoot("4-transfert-preparation", PcRole.New, new FrozenSide { Phase = TransferPhase.ReceivingList });
        await Shoot("4-transfert-pause", PcRole.New, new FrozenSide { Phase = TransferPhase.Paused, Progress = progress }, new PowerState(true, false));
        // Le temps avance d'un coup : une coupure qui dure, puis un retour de veille.
        foreach (bool forgotten in new[] { false, true })
            await PageAsync(forgotten ? "4-transfert-code-a-refaire" : "4-transfert-coupure", PcRole.Old, (env, main) => new TransferViewModel(env, new FrozenSide { IsConnected = false, NeedsNewCode = forgotten, Progress = progress }, main.Band, PcRole.Old, Idle), LinkState.Lost, ready: p =>
            {
                Env.Ahead += 13_000;
                return ((TransferViewModel)p).HelpText is not null;
            });
        await PageAsync("4-transfert-apres-veille", PcRole.Old, (env, main) =>
        {
            env.Sleep.Look();
            Env.Ahead += 12 * 60_000;
            env.Sleep.Look();
            return new TransferViewModel(env, new FrozenSide { Progress = progress }, main.Band, PcRole.Old, Idle);
        });
        await Shoot("4-transfert-plein", PcRole.New, new FrozenSide { Phase = TransferPhase.DiskFull, Progress = progress });
        await Shoot("4-transfert-question", PcRole.New, new FrozenSide { Progress = progress }, question: new Question("Arrêter le transfert ?",
            "Ce qui est déjà copié restera sur le nouveau PC, mais il faudra tout recommencer pour copier le reste. Pour une simple interruption, utilisez plutôt Pause.", "Arrêter le transfert", "Continuer", IsRisky: true));
    }

    private static readonly SoftwareEntry[] Software =
    [
        new("7-Zip 24.08 (x64)", "Igor Pavlov", "24.08", "7zip.7zip"),
        new("Discord", "Discord Inc.", "1.0.9", "Discord.Discord"),
        new("Mozilla Firefox (x64 fr)", "Mozilla", "131.0", "Mozilla.Firefox"),
        new("LibreOffice 24.8", "The Document Foundation", "24.8", "TheDocumentFoundation.LibreOffice"),
        new("Spotify", "Spotify AB", "1.2", "Spotify.Spotify"),
        new("Steam", "Valve Corporation", "2.10", "Valve.Steam"),
        new("VLC media player", "VideoLAN", "3.0.21", "VideoLAN.VLC"),
        new("Epson Scan 2", "Seiko Epson Corporation", "6.5", null),
        new("Logiciel de comptabilité Ciel 2019", "Sage", "24.0", null),
        new("Solitaire & Casual Games", null, null, null) { StoreFamily = "Exemple.Solitaire_8wekyb3d8bbwe" },
    ];

    private static async Task SoftwareAsync()
    {
        static bool Ready(PageViewModel page) => !((SoftwareViewModel)page).IsChecking;
        await PageAsync("5-logiciels", PcRole.New, (env, _) => new SoftwareViewModel(env, Software, _ => { }), LinkState.Done, fraction: 1, ready: Ready);
        await PageAsync("5-logiciels-fin", PcRole.New, (env, _) => new SoftwareViewModel(env, Software, _ => { }), LinkState.Done, fraction: 1, scroll: 5000, ready: Ready);
        await PageAsync("5-logiciels-hors-ligne", PcRole.New, (env, _) => new SoftwareViewModel(env, Software, _ => { }), LinkState.Done, fraction: 1, software: new FakeInstaller { Internet = false }, ready: p => Ready(p) && ((SoftwareViewModel)p).IsOffline);
        await PageAsync("5-logiciels-main", PcRole.New, (env, _) => new SoftwareViewModel(env, [.. Software.Where(s => s.WingetId is null)], _ => { }), LinkState.Done, fraction: 1, ready: Ready);
        if (Wanted("5-logiciels-installation"))
        {
            var installer = new FakeInstaller { Answer = s => s.Name.StartsWith("Spotify", StringComparison.Ordinal) ? null : s.Name.StartsWith("LibreOffice", StringComparison.Ordinal) ? new InstallResult(InstallOutcome.Failed, "0x8a150011") : new InstallResult(InstallOutcome.Installed) };
            SoftwareViewModel page = null!;
            await PageAsync("5-logiciels-installation", PcRole.New, (env, _) =>
            {
                page = new SoftwareViewModel(env, Software, _ => { }) { Reminder = "3 fichiers n'ont pas pu être copiés. Laissez l'ancien PC allumé : vous pourrez réessayer au bilan, juste après.", LeaveAfter = TimeSpan.Zero };
                page.InstallCommand.Execute(null);
                return page;
            }, LinkState.Done, fraction: 1, software: installer, ready: _ => page.Rows.Any(r => r.IsInstalling && r.Name == "Spotify"));
            await PageAsync("5-logiciels-installation-arret", PcRole.New, (env, _) =>
            {
                page = new SoftwareViewModel(env, Software, _ => { }) { LeaveAfter = TimeSpan.Zero };
                page.InstallCommand.Execute(null);
                return page;
            }, LinkState.Done, fraction: 1, software: installer, ready: _ =>
            {
                if (!page.StopAsked && page.Rows.Any(r => r.IsInstalling && r.Name == "Spotify")) page.StopCommand.Execute(null);
                return page.StopAsked;
            });
        }
        await PageAsync("5-logiciels-indisponible", PcRole.New, (env, _) => new SoftwareViewModel(env, Software, _ => { }), LinkState.Done, fraction: 1, software: new FakeInstaller(available: false), ready: Ready);
    }

    private static async Task SummaryAsync()
    {
        var places = new ResultPlace[]
        {
            new("Bureau", @"C:\Users\marie\Desktop", 214), new("Documents", @"C:\Users\marie\Documents", 18_344), new("Images", @"C:\Users\marie\Ancien PC\Images", 96_021), new("Disque D", @"D:\Ancien PC\Disque D", 33_651),
        };
        var good = new TransferResults
        {
            Balance = new Balance(147_002, 394 * Go, 1_228, 0, 0, 312, 0), Places = places, ReportFile = @"C:\Users\marie\Ancien PC\Rapport.html", RenamedFiles = 4, NextSteps = Steps(),
        };
        var bad = good with
        {
            Balance = good.Balance with { Copied = 146_999, Failed = 3 },
            Failures =
            [
                new("Documents", @"Outlook\archive 2019.pst", Reasons.Describe(Reason.Locked)),
                new("Images", @"2016\Noël\IMG_2231.JPG", Reasons.Describe(Reason.ReadError)),
                new("Disque D", @"Sauvegardes\compta.bak", Reasons.Describe(Reason.AccessDenied)),
            ],
        };
        var progress = new TransferSnapshot { Files = 148_230, DoneFiles = 148_230, CopiedFiles = 146_999, CopiedBytes = 394 * Go, IdenticalFiles = 1_228, FailedFiles = 3 };
        Task Done() => Task.CompletedTask;
        await PageAsync("6-bilan", PcRole.New, (env, _) => new SummaryViewModel(env, PcRole.New, good, progress, true, null, Done), LinkState.Done, fraction: 1);
        await PageAsync("6-bilan-erreurs", PcRole.New, (env, _) => new SummaryViewModel(env, PcRole.New, bad, progress, true, () => { }, Done), LinkState.Done, fraction: 1);
        await PageAsync("6-bilan-suite", PcRole.New, (env, _) => new SummaryViewModel(env, PcRole.New, bad, progress, true, () => { }, Done), LinkState.Done, fraction: 1, scroll: 520);
        await PageAsync("6-bilan-fin", PcRole.New, (env, _) => new SummaryViewModel(env, PcRole.New, bad, progress, true, () => { }, Done), LinkState.Done, fraction: 1, scroll: 5000);
        await PageAsync("6-bilan-ancien", PcRole.Old, (env, _) => new SummaryViewModel(env, PcRole.Old, null, progress with { FailedFiles = 0 }, true, () => { }, Done), LinkState.Done, fraction: 1);
        await PageAsync("6-bilan-ancien-erreurs", PcRole.Old, (env, _) => new SummaryViewModel(env, PcRole.Old, null, progress with { UnreadableItems = 2 }, true, () => { }, Done) { IsReachable = false }, LinkState.Done, fraction: 1);
        await PageAsync("6-bilan-sans-rapport", PcRole.New, (env, _) => new SummaryViewModel(env, PcRole.New, null, progress, true, () => { }, Done), LinkState.Done, fraction: 1);
        await PageAsync("6-bilan-arrete", PcRole.New, (env, _) => new SummaryViewModel(env, PcRole.New, bad with { Balance = bad.Balance with { Copied = 61_000, CopiedBytes = 171 * Go, Remaining = 85_999 } }, progress, false, null, Done), LinkState.None);
    }

    /// <summary>Les vrais textes de fin, lus dans un journal d'essai.</summary>
    private static IReadOnlyList<NextStep> Steps()
    {
        Directory.CreateDirectory(_work);
        using var journal = TransferJournal.Create(Path.Combine(_work, $"journal-{Guid.NewGuid():N}.db"));
        (RootKind Kind, string Place)[] roots = [(RootKind.Bookmarks, @"C:\Users\marie\Ancien PC\Favoris des navigateurs"), (RootKind.SteamGame, @"C:\Program Files (x86)\Steam\steamapps"), (RootKind.SteamGame, @"D:\SteamLibrary\steamapps"),
            (RootKind.SteamData, @"C:\Users\marie\Ancien PC\Captures et sauvegardes Steam"), (RootKind.Software, @"C:\Users\marie\Ancien PC\Liste des logiciels à réinstaller")];
        journal.SaveRoots([.. roots.Select((r, i) => new TransferRoot(i + 1, r.Kind, r.Kind.ToString(), "", 1, 1))]);
        journal.AddFiles([.. roots.Select((r, i) => new ManifestFile(i + 1, i + 1, "appmanifest_1.acf", 1, 0, 0, 0))]);
        for (int i = 0; i < roots.Length; i++) journal.SaveDestination(i + 1, roots[i].Place);
        journal.SaveFinished([.. roots.Select((r, i) => new FileEntry { Id = i + 1, RootId = i + 1, Path = "f", Size = 1, State = FileState.Copied, Destination = "f", Sha256 = new byte[32] })]);
        return NextSteps.Read(journal, [@"C:\Program Files (x86)\Steam\steamapps"], 3, wallpaperApplied: true);
    }

    /// <summary>Les deux PC pour de vrai, reliés par le réseau interne : code, demande, association et choix.</summary>
    private static async Task RealPairAsync()
    {
        var network = new LoopbackNetworkView(_port, _port + 1) { PretendKind = LinkKind.WiFi };
        LocalDrive[] drives = [new(@"C:\", "Windows", 212 * Go, 476 * Go), new(@"D:\", "Données", 640 * Go, 931 * Go)];
        Env.HidePictures = _only.Contains("3-choix-dossier");
        var newEnv = Env.Create(Path.Combine(_work, "neuf"), "PC-NEUF", network, _ui, drives);
        var oldEnv = Env.Create(Path.Combine(_work, "ancien"), "PC-SALON", network, _ui, software: new FakeInstaller { Entries = Software });
        OpenSteam(newEnv, false);
        OpenSteam(oldEnv, false, "Hollow Knight", "Portal 2", "Cities Skylines", "Stardew Valley", "Rocket League", "Terraria");
        string oldProfile = Path.Combine(_work, "ancien", "profil");
        Directory.CreateDirectory(Path.Combine(oldProfile, @"AppData\Roaming"));
        Directory.CreateDirectory(Path.Combine(oldProfile, @"AppData\Local\Google\Chrome\User Data\Default"));
        File.WriteAllText(Path.Combine(oldProfile, @"AppData\Local\Google\Chrome\User Data\Default\Bookmarks"), """{ "roots": { "bookmark_bar": { "children": [ { "name": "Tarte", "type": "url", "url": "https://tarte.example/" } ], "type": "folder" } } }""");
        File.WriteAllBytes(Path.Combine(oldProfile, "fond.png"), Convert.FromHexString("89504E470D0A1A0A00"));
        foreach (var folder in new[] { KnownFolder.Desktop, KnownFolder.Documents, KnownFolder.Pictures, KnownFolder.Videos, KnownFolder.Music, KnownFolder.Downloads, KnownFolder.SavedGames })
            File.WriteAllText(Path.Combine(oldEnv.Folders.FindOrCreate(folder), "exemple.txt"), "exemple");

        var oldMain = NewWindow(oldEnv, out var oldWindow);
        oldMain.ChooseRole(PcRole.Old);
        var pairing = (PairOldViewModel)oldMain.Page;
        if (Wanted("2-associer-recherche")) await ShootAsync(oldWindow, "2-associer-recherche");
        if (Wanted("2-associer-adresse"))
        {
            pairing.UseAddress = true;
            pairing.Address = "192.168.1.23";
            await ShootAsync(oldWindow, "2-associer-adresse");
            pairing.UseAddress = false;
        }

        var newMain = NewWindow(newEnv, out var newWindow);
        newMain.ChooseRole(PcRole.New);
        await UntilAsync(() => newMain.Page is PairNewViewModel);
        var showing = (PairNewViewModel)newMain.Page;
        if (Wanted("2-code")) await ShootAsync(newWindow, "2-code");

        if (!await UntilAsync(() => pairing.HasPcs)) throw new TimeoutException("Nouveau PC introuvable.");
        pairing.Code = "000";
        if (Wanted("2-associer")) await ShootAsync(oldWindow, "2-associer");
        pairing.Code = showing.Code == "000000" ? "111111" : "000000";
        pairing.ConnectCommand.Execute(null);
        await UntilAsync(() => pairing.Error is not null);
        if (Wanted("2-associer-erreur")) await ShootAsync(oldWindow, "2-associer-erreur");
        pairing.Code = showing.Code;
        pairing.ConnectCommand.Execute(null);
        if (!await UntilAsync(() => showing.IsAsking && pairing.IsWaiting)) throw new TimeoutException("Demande non reçue.");
        if (Wanted("2-code-demande")) await ShootAsync(newWindow, "2-code-demande");
        if (Wanted("2-associer-accord")) await ShootAsync(oldWindow, "2-associer-accord");
        showing.AcceptCommand.Execute(null);
        if (!await UntilAsync(() => oldMain.Page is ChooseViewModel)) throw new TimeoutException("Association non terminée.");

        var choose = (ChooseViewModel)oldMain.Page;
        await UntilAsync(() => !choose.IsAnalysing && choose.Duration is { } d && d.Value != "…");
        long[] sizes = [2 * Go, 18 * Go, 96 * Go, 141 * Go, 22 * Go, 9 * Go, 1 * Go];
        long[] files = [214, 18_344, 96_021, 1_204, 6_112, 803, 97];
        int i = 0;
        foreach (var row in choose.Groups.SelectMany(g => g.Rows).Where(r => !RootKinds.IsPrepared(r.Kind)))
        {
            row.Update(new ScanTotals { Files = files[i % 7], Bytes = sizes[i % 7], OnlineOnlyFiles = i == 2 ? 312 : 0 }, true);
            i++;
        }
        choose.Refresh();
        if (Wanted("3-choix")) await ShootAsync(oldWindow, "3-choix");
        if (Env.HidePictures) await ShootAsync(oldWindow, "3-choix-dossier");
        if (Wanted("3-choix-suite")) await ShootAsync(oldWindow, "3-choix-suite", scroll: 560);
        if (Wanted("3-choix-fin")) await ShootAsync(oldWindow, "3-choix-fin", scroll: 5000);
        if (Wanted("3-choix-mots-de-passe"))
        {
            choose.PasswordsCommand.Execute(null);
            await ShootAsync(oldWindow, "3-choix-mots-de-passe");
            oldMain.Dialog!.YesCommand.Execute(null);
        }
        if (Wanted("3-choix-steam"))
        {
            var big = choose.Groups.SelectMany(g => g.Rows).Where(r => r.Bytes > 25 * Go).ToList();
            foreach (var row in big) row.IsChecked = false;
            ((SteamInFolder)oldEnv.Steam).IsRunning = true;
            if (!await UntilAsync(() => choose.CanCloseSteam)) throw new TimeoutException("Steam ouvert.");
            await ShootAsync(oldWindow, "3-choix-steam", scroll: 560);
            ((SteamInFolder)oldEnv.Steam).IsRunning = false;
            foreach (var row in big) row.IsChecked = true;
        }
        choose.SuggestCommand.Execute(null);
        if (Wanted("3-choix-range")) await ShootAsync(oldWindow, "3-choix-range", scroll: 1);
        newWindow.Hide();
        await Task.Run(newMain.Shutdown);
        if (Wanted("3-choix-liaison"))
        {
            // Le nouveau PC a été fermé : d'abord une simple ligne, puis de quoi agir.
            if (!await UntilAsync(() => choose.WaitText is not null)) throw new TimeoutException("Bouton inactif.");
            await ShootAsync(oldWindow, "3-choix-liaison");
            if (!await UntilAsync(() =>
            {
                Env.Ahead += 2_000;
                return choose.CutText is not null;
            })) throw new TimeoutException("Conseil.");
            await ShootAsync(oldWindow, "3-choix-liaison-longue");
        }
        oldWindow.Hide();
        await Task.Run(oldMain.Shutdown);
    }
}
