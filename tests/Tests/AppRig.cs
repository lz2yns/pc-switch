using System.Collections.Concurrent;
using System.Windows.Input;
using System.Windows.Threading;
using PcSwitch.App.Services;
using PcSwitch.App.ViewModels;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Extras;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Platform;
using PcSwitch.Core.Scan;
using PcSwitch.Core.Software;
using PcSwitch.Core.Steam;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;
using PcSwitch.TestHost;

namespace PcSwitch.Tests;

/// <summary>Fil unique de l'interface, comme celui de WPF : les pages n'y sont jamais appelées de deux endroits à la fois.</summary>
internal sealed class TestUi : SynchronizationContext, IUi, IDisposable
{
    private readonly BlockingCollection<Action> _queue = [];
    private readonly Dispatcher? _dispatcher;

    /// <summary>Le fil d'une vraie fenêtre WPF.</summary>
    public TestUi(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public TestUi(string name)
    {
        new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var action in _queue.GetConsumingEnumerable()) Watch(action);
        }) { IsBackground = true, Name = name }.Start();
    }

    private void Watch(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Errors.Enqueue(e);
        }
    }

    /// <summary>Ce qui aurait fait planter la vraie application.</summary>
    public ConcurrentQueue<Exception> Errors { get; } = new();

    public void Post(Action action)
    {
        if (_dispatcher is not null)
        {
            _dispatcher.BeginInvoke(Watch, action);
            return;
        }
        try
        {
            _queue.Add(action);
        }
        catch (InvalidOperationException)
        {
            // Nouvelle tardive, après la fin de l'essai.
        }
    }

    public override void Post(SendOrPostCallback d, object? state) => Post(() => d(state));

    public T Get<T>(Func<T> read)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                done.SetResult(read());
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        return done.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
    }

    public void Run(Action action) => Get(() =>
    {
        action();
        return 0;
    });

    public IDisposable Every(TimeSpan interval, Action tick) => new Ticker(this, interval, tick);

    private sealed class Ticker : IDisposable
    {
        private readonly Timer _timer;
        private bool _stopped;

        public Ticker(TestUi ui, TimeSpan interval, Action tick) => _timer = new Timer(_ => ui.Post(() =>
        {
            if (!_stopped) tick();
        }), null, interval, interval);

        public void Dispose()
        {
            _stopped = true;
            _timer.Dispose();
        }
    }

    public void Dispose() => _queue.CompleteAdding();
}

internal sealed class RecordingDialogs : IDialogs
{
    public string? Folder { get; set; }
    public string? ReportFile { get; set; }
    public ConcurrentQueue<string> Opened { get; } = new();
    public int Attention;

    public string? PickFolder(string title) => Folder;
    public string? PickReportFile(string suggestedName) => ReportFile;
    public void Open(string path) => Opened.Enqueue(path);
    public void CallAttention() => Interlocked.Increment(ref Attention);
}

/// <summary>Pare-feu imaginaire : retient seulement si le passage est ouvert.</summary>
internal sealed class RecordingFirewall : IFirewallGate
{
    public FirewallStatus Status { get; set; } = FirewallStatus.NeedsRule;
    public bool UserAgrees { get; set; } = true;
    public bool KeptForResume { get; private set; }
    public bool IsOpenedByUs { get; private set; }

    public FirewallStatus Check() => IsOpenedByUs ? FirewallStatus.Open : Status;
    public Task<bool> OpenAsync() => Task.FromResult(IsOpenedByUs = UserAgrees);
    public void KeepIfInterrupted(bool keep) => KeptForResume = keep;

    public Task<bool> CloseAsync()
    {
        IsOpenedByUs = false;
        return Task.FromResult(true);
    }

    public Task<bool> CloseLeftoverAsync() => CloseAsync();
}

/// <summary>Logiciels imaginaires d'un PC : rien n'est lu ni installé pour de vrai.</summary>
internal sealed class FakeSoftware : ISoftwareLister, ISoftwareInstaller
{
    public IReadOnlyList<SoftwareEntry> Entries { get; set; } = [];
    public bool Available { get; set; } = true;
    public bool Internet { get; set; } = true;
    public InstalledSoftware Installed { get; set; } = InstalledSoftware.Nothing;

    /// <summary>Résultat de chaque installation. Une tâche inachevée imite un installateur bloqué.</summary>
    public Func<SoftwareEntry, Task<InstallResult>> Install { get; set; } = _ => Task.FromResult(new InstallResult(InstallOutcome.Installed));
    public ConcurrentQueue<string> Asked { get; } = new();

    public Task<SoftwareList> ListAsync(CancellationToken ct) => Task.FromResult(new SoftwareList(Entries, Available));
    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(Available);
    public Task<InstalledSoftware> FindInstalledAsync(CancellationToken ct) => Task.FromResult(Installed);
    public bool HasInternet() => Internet;

    public async Task<InstallResult> InstallAsync(SoftwareEntry software, CancellationToken ct)
    {
        Asked.Enqueue(software.WingetId!);
        try
        {
            return await Install(software).WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(InstallOutcome.LeftRunning);
        }
    }
}

/// <summary>Un PC entier tel que l'utilisateur le voit : la fenêtre, ses pages et ses boutons, sans l'affichage.</summary>
internal sealed class AppPc : IDisposable
{
    private readonly string _folder;
    private readonly INetworkView _network;
    private MainViewModel? _main;
    private int _awake;
    private long _ahead;

    /// <param name="window">Fil d'une vraie fenêtre WPF, au lieu de celui des essais.</param>
    public AppPc(TestArea area, string name, INetworkView network, Dispatcher? window = null)
    {
        Name = name;
        _folder = area.Folder(name);
        _network = network;
        Ui = window is null ? new TestUi(name) : new TestUi(window);
        Directory.CreateDirectory(Profile);
        SteamFolder = Path.Combine(_folder, "Steam");
        Steam = new SteamInFolder(SteamFolder);
        Wallpaper = new WallpaperInFolder(Profile);
        Sleep = new SleepWatch(() => Now);
    }

    public string Name { get; }
    public string Profile => Path.Combine(_folder, "profil");
    public TestUi Ui { get; }
    public RecordingDialogs Dialogs { get; } = new();
    public RecordingFirewall Firewall { get; } = new();
    public string SteamFolder { get; }
    public SteamInFolder Steam { get; }
    public WallpaperInFolder Wallpaper { get; }
    public FakeSoftware Software { get; } = new();
    public SessionFiles Files => new(Path.Combine(_folder, "travail"));
    public Func<IReadOnlyList<LocalDrive>>? Drives { get; set; }

    /// <summary>Pour jouer PC Switch ouvert depuis une clé USB.</summary>
    public IRelocation? Relocation { get; set; }
    public bool JustCopied { get; set; }

    /// <summary>Dossiers de ce PC reliés à OneDrive.</summary>
    public IReadOnlyList<string> CloudFolders { get; set; } = [];

    /// <summary>Dossiers personnels que Windows ne trouve pas sur ce PC (déplacés sur un disque débranché, par exemple).</summary>
    public IReadOnlyList<KnownFolder> MissingFolders { get; set; } = [];

    private sealed class BrokenFolders(IKnownFolders folders, Func<IReadOnlyList<KnownFolder>> missing) : IKnownFolders
    {
        public IReadOnlyList<string> CloudFolders => folders.CloudFolders;
        public string? Find(KnownFolder folder) => missing().Contains(folder) ? null : folders.Find(folder);
        public string FindOrCreate(KnownFolder folder) => missing().Contains(folder) ? throw new DirectoryNotFoundException("Windows ne trouve pas le dossier " + folder) : folders.FindOrCreate(folder);
    }

    /// <summary>L'heure de ce PC, en millisecondes. Avance toute seule, et par bonds quand un test l'augmente.</summary>
    public long Now { get => System.Environment.TickCount64 + Interlocked.Read(ref _ahead); set => Interlocked.Exchange(ref _ahead, value - System.Environment.TickCount64); }
    public SleepWatch Sleep { get; }

    /// <summary>L'application demande à Windows de ne pas s'endormir.</summary>
    public bool KeepsAwake => Volatile.Read(ref _awake) > 0;
    public bool ReopensAfterRestart { get; private set; }
    public bool IsClosed { get; private set; }

    public string Folder(KnownFolder folder) => new FolderSetUnder(Profile).FindOrCreate(folder);

    private sealed class Release(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    public AppEnvironment CreateEnvironment() => new()
    {
        PcName = Name,
        Files = Files,
        Network = _network,
        Folders = new BrokenFolders(new FolderSetUnder(Profile) { CloudFolders = CloudFolders }, () => MissingFolders),
        Locations = new SystemLocations { Windows = [System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows)] },
        Ui = Ui,
        Dialogs = Dialogs,
        Firewall = Firewall,
        Steam = Steam,
        Wallpaper = Wallpaper,
        Software = Software,
        Installer = Software,
        Relocation = Relocation,
        JustCopied = JustCopied,
        SourceDrives = () => [],
        Sleep = Sleep,
        Clock = () => Now,
        DestinationDrives = () => Drives?.Invoke() ?? DriveList.Fixed(),
        Power = () => new PowerState(true, false),
        KeepAwake = () =>
        {
            Interlocked.Increment(ref _awake);
            return new Release(() => Interlocked.Decrement(ref _awake));
        },
        ReopenAfterRestart = wanted => ReopensAfterRestart = wanted,
        // Petits blocs : le transfert dure assez longtemps pour être interrompu au milieu.
        Options = new TransferOptions
        {
            BlockSize = 32 * 1024, RetryDelay = TimeSpan.FromMilliseconds(30), ReconnectDelay = TimeSpan.FromMilliseconds(20), FreeSpaceFloor = 0,
            CheckpointBytes = 256 * 1024, CheckpointInterval = TimeSpan.FromMilliseconds(100), MaxUnverifiedBytes = 512 * 1024,
            WindowBytes = 256 * 1024, SmallQueueBytes = 512 * 1024, SmallWriters = 4, SmallReaders = 4,
        },
        Timings = new SessionTimings
        {
            PingEvery = TimeSpan.FromMilliseconds(100), SilenceLimit = TimeSpan.FromSeconds(4), RetryConnect = TimeSpan.FromMilliseconds(50),
            StatusEvery = TimeSpan.FromMilliseconds(40), SpeedTest = TimeSpan.FromMilliseconds(100), BetterPathAfter = TimeSpan.FromMilliseconds(200),
        },
    };

    /// <summary>Ouvre l'application, et choisit « ancien » ou « nouveau » si l'accueil s'affiche.</summary>
    public void Open(PcRole? role = null)
    {
        Directory.CreateDirectory(Files.Folder);
        IsClosed = false;
        Ui.Run(() =>
        {
            var main = _main = new MainViewModel(CreateEnvironment());
            main.CloseRequested += () => IsClosed = true;
            main.Start();
            if (role is { } r)
            {
                Assert.IsType<WelcomeViewModel>(main.Page);
                main.ChooseRole(r);
            }
        });
    }

    /// <summary>La fenêtre a disparu : ferme proprement ce qui reste, comme à la fin du programme.</summary>
    public void EndProgram()
    {
        Ui.Run(() => _main!.Shutdown());
        _main = null;
    }

    public MainViewModel Main => _main!;

    /// <summary>Attend que cette page s'affiche, dans l'état voulu.</summary>
    public T See<T>(string what, Func<T, bool>? when = null, int seconds = 30) where T : PageViewModel
    {
        T? page = null;
        TwoPcs.Until(() => (page = Ui.Get(() => Main.Page is T p && (when is null || when(p)) ? p : null)) is not null, () => $"{what} ({Name} : {Describe()})", seconds);
        return page!;
    }

    private string Describe() => Ui.Get(() =>
    {
        var page = Main.Page;
        string details = string.Join(" ; ", new[] { "Title", "Lead", "Error", "Problem", "MissingText", "CopiedText", "HelpText" }.Select(n => page.GetType().GetProperty(n)?.GetValue(page) as string).Where(t => !string.IsNullOrEmpty(t)));
        return page.GetType().Name + " " + details + string.Concat(Ui.Errors.Select(e => "\n" + e));
    });

    /// <summary>Clique sur un bouton, qui doit être actif.</summary>
    public void Click<T>(Func<T, ICommand> button) where T : PageViewModel => Ui.Run(() =>
    {
        var command = button(Assert.IsType<T>(Main.Page));
        Assert.True(command.CanExecute(null), "Bouton inactif sur " + typeof(T).Name);
        command.Execute(null);
    });

    /// <summary>Attend la question posée par-dessus la page et y répond.</summary>
    public Question Answer(bool yes)
    {
        DialogViewModel? dialog = null;
        TwoPcs.Until(() => (dialog = Ui.Get(() => Main.Dialog)) is not null, "question");
        Ui.Run(() => (yes ? dialog!.YesCommand : dialog!.NoCommand).Execute(null));
        return dialog!.Question;
    }

    public void ClickClose() => Ui.Run(() => _ = Main.CloseAsync());

    public void Dispose()
    {
        if (_main is not null) EndProgram();
        var errors = Ui.Errors.ToList();
        Ui.Dispose();
        Assert.Empty(errors);
    }
}

/// <summary>Les deux applications complètes, reliées par le vrai réseau chiffré.</summary>
internal sealed class TwoApps : IDisposable
{
    private const int Slots = 60, PortsPerSlot = 200;
    private static int _nextPort = 23000 + ReserveSlot() * PortsPerSlot;
    private static Mutex? _slot;

    /// <summary>Une plage de ports par processus, réservée jusqu'à sa fin : plusieurs séries peuvent tourner en même temps.</summary>
    private static int ReserveSlot()
    {
        for (int i = Environment.ProcessId / 4 % Slots; ; i = (i + 1) % Slots)
        {
            var mutex = new Mutex(false, "PC Switch - tests - ports " + i, out bool isMine);
            if (isMine)
            {
                _slot = mutex;
                return i;
            }
            mutex.Dispose();
        }
    }


    /// <param name="window">Fil d'une vraie fenêtre WPF pour le nouveau PC.</param>
    public TwoApps(Dispatcher? window = null)
    {
        int port = Interlocked.Add(ref _nextPort, 4);
        Network = new LoopbackNetworkView(port, port + 1);
        Old = new AppPc(Area, "PC-SALON", Network);
        New = new AppPc(Area, "PC-NEUF", Network, window);
    }

    public TestArea Area { get; } = new();
    public LoopbackNetworkView Network { get; }
    public AppPc Old { get; }
    public AppPc New { get; }

    private static readonly KnownFolder[] Filled = [KnownFolder.Desktop, KnownFolder.Documents, KnownFolder.Pictures, KnownFolder.Videos];

    /// <summary>Un ancien PC habité : quatre dossiers personnels remplis.</summary>
    /// <param name="heavy">Assez de données (une centaine de Mo) pour que le transfert puisse être interrompu en route.</param>
    public void Fill(int smallFiles = 60, int largeMb = 4, bool heavy = false)
    {
        int seed = 1;
        foreach (var folder in Filled) TestData.Generate(Old.Folder(folder), smallFiles, folder == KnownFolder.Videos ? largeMb * 1024L * 1024 : 0, seed++, mediumFiles: heavy && folder == KnownFolder.Documents);
    }

    /// <param name="folderDates">Faux après un arrêt suivi d'un nouveau transfert : les dossiers sont alors déjà là, et ne sont plus à nous.</param>
    public void AssertIdentical(bool folderDates = true)
    {
        foreach (var folder in Filled)
        {
            var differences = FolderSnapshot.Take(Old.Folder(folder)).Differences(FolderSnapshot.Take(New.Folder(folder)), folderDates);
            Assert.Empty(differences);
        }
    }

    /// <summary>Texte affiché, avec des espaces ordinaires pour le comparer facilement.</summary>
    public static string Plain(string? text) => (text ?? "").Replace('\u00A0', ' ').Replace('\u202F', ' ');

    /// <summary>Du premier clic jusqu'aux cases à cocher.</summary>
    public ChooseViewModel Pair()
    {
        ShowCode();
        TypeCode(New.See<PairNewViewModel>("code affiché", p => p.Code.Length == 6).Code);
        Accept();
        New.See<WaitViewModel>("attente du choix");
        return Old.See<ChooseViewModel>("analyse finie", p => !p.IsAnalysing && p.Space is not null);
    }

    /// <summary>Les deux applications sont ouvertes, l'ancien PC a trouvé le nouveau.</summary>
    public void ShowCode()
    {
        New.Open(PcRole.New);
        New.See<FirewallViewModel>("explication de l'autorisation");
        New.Click<FirewallViewModel>(p => p.AllowCommand);
        New.See<PairNewViewModel>("code affiché", p => p.Code.Length == 6);
        Old.Open(PcRole.Old);
        Old.See<PairOldViewModel>("nouveau PC trouvé", p => p.Selected is not null);
    }

    /// <summary>Lance le transfert et attend que des fichiers passent réellement.</summary>
    public void StartAndSeeMoving()
    {
        Old.Click<ChooseViewModel>(p => p.StartCommand);
        New.See<TransferViewModel>("copie en cours", p => p.IsMoving && Moved(New) > 0.02);
        Assert.True(New.KeepsAwake && New.ReopensAfterRestart && New.Firewall.KeptForResume);
    }

    public static double Moved(AppPc pc) => pc.Main.Band.Fraction;

    /// <summary>Les deux bilans, une fois affichés.</summary>
    public (SummaryViewModel New, SummaryViewModel Old) SeeSummaries(Func<SummaryViewModel, bool>? when = null) =>
        (New.See("bilan du nouveau PC", when, 60), Old.See("bilan de l'ancien PC", when, 60));

    public string[] Reports => Directory.Exists(CommonFolder) ? Directory.GetFiles(CommonFolder, "*.html") : [];
    public string CommonFolder => Path.Combine(New.Profile, "Ancien PC");

    public void TypeCode(string code)
    {
        Old.Ui.Run(() => ((PairOldViewModel)Old.Main.Page).Code = code);
        Old.Click<PairOldViewModel>(p => p.ConnectCommand);
    }

    public void Accept()
    {
        Assert.Equal(Old.Name, New.See<PairNewViewModel>("demande", p => p.IsAsking).PeerName);
        New.Click<PairNewViewModel>(p => p.AcceptCommand);
    }

    public void Dispose()
    {
        try
        {
            Old.Dispose();
        }
        finally
        {
            New.Dispose();
            Area.Dispose();
        }
    }
}
