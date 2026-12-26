using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Platform;
using PcSwitch.Core.Scan;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;
using PcSwitch.TestHost;

namespace PcSwitch.Tests;

/// <summary>Un « câble réseau » entre les deux PC, que l'on peut couper, figer ou rendre injoignable.</summary>
public sealed class Cable : IDisposable
{
    private readonly Socket _listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    private readonly int _target;
    private readonly ConcurrentDictionary<Socket, byte> _open = new();
    private readonly ManualResetEventSlim _flowing = new(true);
    private long _forwarded, _cutAt = long.MaxValue;
    private int _connections, _deadUpTo;

    public Cable(int target, string address = "127.0.0.1", int port = 0)
    {
        _target = target;
        _listener.Bind(new IPEndPoint(IPAddress.Parse(address), port));
        _listener.Listen(32);
        Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
        new Thread(AcceptLoop) { IsBackground = true }.Start();
    }

    public int Port { get; }

    /// <summary>Octets passés de l'ancien PC vers le nouveau.</summary>
    public long Forwarded => Interlocked.Read(ref _forwarded);

    public int Cuts;
    public bool Unplugged { get; set; }

    /// <summary>Coupe net toutes les connexions quand ce nombre d'octets sera passé.</summary>
    public void CutAfter(long more) => Interlocked.Exchange(ref _cutAt, Forwarded + more);

    public void Cut()
    {
        Interlocked.Increment(ref Cuts);
        foreach (var socket in _open.Keys) Close(socket);
    }

    /// <summary>Plus rien ne passe, mais personne n'est prévenu (Wi-Fi perdu, PC en veille).</summary>
    public void Freeze() => _flowing.Reset();
    public void Unfreeze() => _flowing.Set();

    /// <summary>Les connexions déjà ouvertes ne transportent plus rien, sans que personne soit prévenu ; les suivantes marchent.</summary>
    public void LoseExisting() => Volatile.Write(ref _deadUpTo, Volatile.Read(ref _connections));

    private void Close(Socket socket)
    {
        _open.TryRemove(socket, out _);
        socket.Dispose();
    }

    private void AcceptLoop()
    {
        try
        {
            while (true)
            {
                var near = _listener.Accept();
                if (Unplugged)
                {
                    near.Dispose();
                    continue;
                }
                var far = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    far.Connect(IPAddress.Loopback, _target);
                }
                catch (SocketException)
                {
                    near.Dispose();
                    far.Dispose();
                    continue;
                }
                near.NoDelay = far.NoDelay = true;
                _open[near] = _open[far] = 0;
                int number = Interlocked.Increment(ref _connections);
                new Thread(() => Pump(near, far, true, number)) { IsBackground = true }.Start();
                new Thread(() => Pump(far, near, false, number)) { IsBackground = true }.Start();
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
        }
    }

    private void Pump(Socket from, Socket to, bool counted, int number)
    {
        byte[] buffer = new byte[64 * 1024];
        try
        {
            for (int n; (n = from.Receive(buffer)) > 0;)
            {
                _flowing.Wait();
                while (number <= Volatile.Read(ref _deadUpTo))
                {
                    if (!_open.ContainsKey(from) || !_open.ContainsKey(to)) return;
                    Thread.Sleep(20);
                }
                if (counted && Interlocked.Add(ref _forwarded, n) >= Interlocked.Read(ref _cutAt))
                {
                    Interlocked.Exchange(ref _cutAt, long.MaxValue);
                    Cut();
                }
                to.Send(buffer, n, SocketFlags.None);
            }
            to.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            Close(from);
            Close(to);
        }
    }

    public void Dispose()
    {
        _listener.Dispose();
        Unfreeze();
        Cut();
    }
}

/// <summary>Deux « PC » complets dans le même processus, reliés par le vrai réseau chiffré à travers un câble que l'on peut couper.</summary>
public sealed class TwoPcs : IDisposable
{
    public TestArea Area { get; } = new();
    public string Source { get; }
    public string NewProfile { get; }
    public FaultyFileSystem Disk { get; } = new();
    public TransferOptions Options { get; set; } = new()
    {
        BlockSize = 64 * 1024,
        RetryDelay = TimeSpan.FromMilliseconds(30),
        ReconnectDelay = TimeSpan.FromMilliseconds(20),
        FreeSpaceFloor = 0,
        CheckpointBytes = 256 * 1024,
        CheckpointInterval = TimeSpan.FromMilliseconds(100),
        MaxUnverifiedBytes = 512 * 1024,
        WindowBytes = 2 * 1024 * 1024,
        SmallQueueBytes = 2 * 1024 * 1024,
        SmallWriters = 4,
        SmallReaders = 4,
    };

    public SessionTimings Timings { get; set; } = new()
    {
        PingEvery = TimeSpan.FromMilliseconds(100),
        SilenceLimit = TimeSpan.FromSeconds(4),
        RetryConnect = TimeSpan.FromMilliseconds(50),
        StatusEvery = TimeSpan.FromMilliseconds(40),
        SpeedTest = TimeSpan.FromMilliseconds(200),
        BetterPathAfter = TimeSpan.FromMilliseconds(200),
    };

    public INetworkView Network { get; set; } = new LoopbackNetworkView(0, 0);
    public IReadOnlyList<LocalDrive>? FakeDrives { get; set; }

    public NewPcHost Host { get; private set; } = null!;
    public OldPcSession Old { get; private set; } = null!;
    public Cable Cable { get; private set; } = null!;
    public DiscoveryClient? Discovery { get; set; }
    public ConcurrentQueue<TransferPhase> PhasesSeenByOld { get; } = new();

    /// <summary>Temps que met le nouveau PC à se présenter (disque externe endormi, par exemple).</summary>
    public TimeSpan DescribeDelay { get; set; }

    /// <summary>Appelés quand chaque PC se présente ; peuvent échouer.</summary>
    public Action? NewDescribes { get; set; }
    public Action? OldDescribes { get; set; }

    /// <summary>Réseau du nouveau PC, s'il n'est pas le même que celui de l'ancien.</summary>
    public INetworkView? NewNetwork { get; set; }

    /// <summary>Les deux PC se parlent sans passer par le câble d'essai.</summary>
    public bool Direct { get; set; }

    private SavedSession _oldSaved = null!;
    private int _port;

    public TwoPcs()
    {
        Source = Path.Combine(Area.Root, "ancien");
        Directory.CreateDirectory(Source);
        NewProfile = Area.Folder("nouveau");
    }

    public SessionFiles OldFiles => new(Path.Combine(Area.Root, "travail-ancien"));
    public SessionFiles NewFiles => new(Path.Combine(Area.Root, "travail-nouveau"));
    public string Destination => Path.Combine(NewProfile, "Documents");
    public NewPcSession New => Host.Session!;

    public DestinationPlanner Planner() => new(new FolderSetUnder(NewProfile)) { ReadDrives = () => FakeDrives ?? DriveList.Fixed() };

    private sealed class FixedPort(INetworkView inner, int port) : INetworkView
    {
        public IReadOnlyList<LocalAdapter> Adapters() => inner.Adapters();
        public IPAddress ListenAddress => inner.ListenAddress;
        public int TcpPort => port;
        public int UdpPort => inner.UdpPort;
    }

    public void StartNew()
    {
        Host = new NewPcHost(Direct ? NewNetwork ?? Network : new FixedPort(Network, _port), NewFiles, "PC-NEUF", saved => new NewPcSession(saved, NewFiles, Planner(), Options, Timings, connection =>
        {
            var planner = Planner();
            Thread.Sleep(DescribeDelay);
            NewDescribes?.Invoke();
            return new NewPcHello("PC-NEUF", LinkKind.Loopback, 0, false, saved.NewPcId, [.. planner.ReadDrives().Select(d => new DriveSpace(d.Root, d.Label, d.Free, d.Total))],
                [.. Enum.GetValues<RootKind>().Select(k => (k, planner.DefaultDrive(k))).Select(x => new PlannedPlace(x.k, x.Item2.DriveRoot, x.Item2.KeptOutOfCloud) { FolderMissing = x.Item2.FolderMissing })], default);
        }, Disk));
        _port = Host.Port;
        Host.PairingRequested += r => Task.Run(() => Host.Accept(r));
        Host.Start();
    }

    /// <summary>Associe les deux PC à travers le câble.</summary>
    public void Pair()
    {
        StartNew();
        Cable = new Cable(Host.Port);
        var path = new NetworkPath(Network.Adapters()[0], Direct ? (NewNetwork ?? Network).ListenAddress : IPAddress.Loopback, LinkKind.Loopback, 0);
        _oldSaved = OldPcSession.Pair(OldFiles, [path], Direct ? Host.Port : Cable.Port, Guid.Empty, Host.Desk.Code, "VIEUX-PC", null, default);
        StartOld();
    }

    public void StartOld()
    {
        var saved = ProtectedFile.Load<SavedSession>(OldFiles.Association)!;
        Assert.Equal(_oldSaved.SessionId, saved.SessionId);
        Old = new OldPcSession(saved, OldFiles, Network, Discovery, Options, Timings, _ =>
        {
            OldDescribes?.Invoke();
            return new OldPcHello("VIEUX-PC", LinkKind.Loopback, true);
        });
        Old.Changed += () =>
        {
            if (Old.Status is { } s && (!PhasesSeenByOld.TryPeek(out _) || PhasesSeenByOld.Last() != s.Phase)) PhasesSeenByOld.Enqueue(s.Phase);
        };
        Old.Start();
    }

    /// <summary>Analyse l'ancien PC et lance le transfert de tout le dossier vers « Documents ».</summary>
    public void Begin(string? otherDrive = null)
    {
        if (Old.Manifest is { } known)
        {
            // Demande refusée puis corrigée : la liste déjà faite sert encore.
            var root = known.Roots[0];
            Old.Begin(known, new StartTransfer([new ChosenRoot(1, RootKind.Documents, "Documents", Source, root.Totals.Files, root.Totals.Bytes, otherDrive)]));
            return;
        }
        var manifest = SourceManifest.Create(OldFiles.Manifest);
        var totals = new SourceScanner(new ExclusionRules(new SystemLocations())).Scan(new ScanRoot { Id = 1, BasePath = Source }, manifest);
        manifest.SaveRoot(new SourceRoot { Id = 1, Kind = RootKind.Documents, Label = "Documents", BasePath = Source, Selected = true, Totals = totals });
        manifest.Flush();
        Old.Begin(manifest, new StartTransfer([new ChosenRoot(1, RootKind.Documents, "Documents", Source, totals.Files, totals.Bytes, otherDrive)]));
    }

    public static void Until(Func<bool> condition, string what, int seconds = 40) => Until(condition, () => what, seconds);

    public static void Until(Func<bool> condition, Func<string> what, int seconds = 40)
    {
        long limit = Environment.TickCount64 + seconds * 1000;
        while (!condition())
        {
            if (Environment.TickCount64 > limit) Assert.Fail("Trop long : " + what());
            Thread.Sleep(5);
        }
    }

    public void UntilFinished() => Until(() => IsFinished,
        () => $"fin du transfert (nouveau : {New.Phase}, {New.Progress.DoneFiles}/{New.Progress.Files}, relié {New.IsConnected} ; ancien : {Old.Status?.Phase}, relié {Old.IsConnected})");

    public bool IsFinished => New.Phase == TransferPhase.Finished && Old.Status?.Phase == TransferPhase.Finished;

    /// <summary>Clique sur l'ancien PC jusqu'à ce que le nouveau obéisse : une coupure au même instant peut perdre un clic.</summary>
    public void Ask(CommandKind command, Func<bool> obeyed)
    {
        long next = 0;
        Until(() =>
        {
            if (obeyed()) return true;
            if (Environment.TickCount64 >= next)
            {
                Old.Ask(command);
                next = Environment.TickCount64 + 3000;
            }
            return false;
        }, "commande " + command);
    }

    public void AssertIdentical() => Assert.Empty(FolderSnapshot.Take(Source).Differences(FolderSnapshot.Take(Destination)));

    public void Dispose()
    {
        Old?.Dispose();
        Host?.Dispose();
        Discovery?.Dispose();
        Cable?.Dispose();
        Area.Dispose();
    }
}

public abstract class SessionTestBase
{
    protected static TwoPcs WithData(int smallFiles = 120, int largeMb = 24)
    {
        var pcs = new TwoPcs();
        TestData.Generate(pcs.Source, smallFiles, largeMb * 1024L * 1024);
        return pcs;
    }
}

public class SessionTransferTests : SessionTestBase
{
    [Fact]
    public void Transfert_complet_puis_adieux()
    {
        using var pcs = WithData();
        var before = FolderSnapshot.Take(pcs.Source);
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null && pcs.New.Peer is not null, "présentations");
        Assert.Equal(("PC-NEUF", "VIEUX-PC", true), (pcs.Old.Peer!.Name, pcs.New.Peer!.Name, pcs.New.Peer.OnBattery));
        Assert.Equal(TransferPhase.WaitingForChoice, pcs.Old.Peer.Phase);
        pcs.Begin();
        pcs.UntilFinished();
        pcs.AssertIdentical();
        Assert.Empty(before.Differences(FolderSnapshot.Take(pcs.Source)));
        var totals = pcs.New.Journal!.ReadTotals();
        Assert.Equal((totals.Files, 0), (totals.CopiedFiles, totals.FailedFiles));
        Assert.Equal(totals.Files, pcs.Old.Status!.Progress.CopiedFiles);

        // L'utilisateur termine sur l'ancien PC : le nouveau est prévenu, et chacun efface ses fichiers de travail.
        var told = new TaskCompletionSource<bool>();
        pcs.New.PeerFinished += told.SetResult;
        pcs.Old.Finish(completed: true);
        Assert.True(told.Task.Wait(5000) && told.Task.Result);
        pcs.New.Finish(completed: true);
        foreach (var files in new[] { pcs.OldFiles, pcs.NewFiles }) Assert.Empty(Directory.GetFileSystemEntries(files.Folder));
        pcs.AssertIdentical();
    }

    [Fact]
    public void Les_noms_de_fichiers_etranges_passent_dans_les_messages()
    {
        // Windows accepte des noms contenant une moitié d'emoji : l'affichage ne doit pas faire tomber la liaison.
        var status = new Status(TransferPhase.Copying, new TransferSnapshot { CurrentFile = "a\uD83D\\é🎄.txt", BytesPerSecond = 1.5, SecondsLeft = null });
        var back = Assert.IsType<Status>(Message.Decode(status.Encode()));
        Assert.EndsWith("é🎄.txt", back.Progress.CurrentFile);
        Assert.Null(back.Progress.SecondsLeft);
    }
}

public class SessionCutTests : SessionTestBase
{
    [Fact]
    public void Coupures_repetees_sans_repartir_de_zero()
    {
        using var pcs = WithData(largeMb: 40);
        long total = FolderSnapshot.Take(pcs.Source, withHashes: false).Items.Values.Sum(i => i.Size);
        pcs.Pair();
        long atStart = pcs.Cable.Forwarded;
        pcs.Begin();
        for (int i = 1; i <= 4; i++)
        {
            pcs.Cable.CutAfter(total / 6);
            TwoPcs.Until(() => pcs.Cable.Cuts == i, "coupure " + i);
        }
        pcs.UntilFinished();
        pcs.AssertIdentical();
        // Chaque coupure peut faire renvoyer ce qui était en route (fenêtre de 2 Mo par flux, 4 flux au plus), jamais davantage.
        long sent = pcs.Cable.Forwarded - atStart;
        Assert.InRange(sent, total, total + total / 10 + 4 * 4 * pcs.Options.WindowBytes);
        Assert.True(sent < 2 * total, $"{sent} octets envoyés pour {total}");
    }

    [Fact]
    public void Reseau_muet_puis_de_retour()
    {
        using var pcs = WithData();
        pcs.Timings = pcs.Timings with { SilenceLimit = TimeSpan.FromMilliseconds(800) };
        pcs.Pair();
        pcs.Begin();
        TwoPcs.Until(() => pcs.New.Progress.DoneBytes > 5_000_000, "début de la copie");
        pcs.Cable.Freeze();
        TwoPcs.Until(() => !pcs.Old.IsConnected && !pcs.New.IsConnected, "perte remarquée des deux côtés");
        long done = pcs.New.Progress.DoneBytes;
        Thread.Sleep(300);
        Assert.InRange(pcs.New.Progress.DoneBytes, done, done + 3_000_000);
        pcs.Cable.Unplugged = true;
        pcs.Cable.Cut();
        pcs.Cable.Unfreeze();
        Thread.Sleep(300);
        Assert.False(pcs.Old.IsConnected);
        pcs.Cable.Unplugged = false;
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

    [Fact]
    public void Coupure_pendant_l_envoi_de_la_liste()
    {
        using var pcs = WithData(smallFiles: 1_500, largeMb: 0);
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null, "présentations");
        pcs.Cable.CutAfter(130_000);
        pcs.Begin();
        TwoPcs.Until(() => pcs.Cable.Cuts == 1, "coupure");
        long received = pcs.New.Journal!.CountList().Files;
        Assert.InRange(received, 0, 1_499);
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

}

public class SessionStatusTests : SessionTestBase
{
    [Fact]
    public void L_ancien_PC_garde_toujours_le_dernier_etat()
    {
        // Un état préparé juste avant une pause ne doit jamais arriver après elle : il resterait affiché sur l'ancien PC.
        using var pcs = new TwoPcs();
        pcs.Timings = pcs.Timings with { StatusEvery = TimeSpan.FromHours(1), RepeatStatus = TimeSpan.FromHours(1) };
        // Un fichier verrouillé, réessayé sans fin : le transfert reste en cours aussi longtemps que voulu.
        pcs.Options = pcs.Options with { MaxAttempts = int.MaxValue, RetryDelay = TimeSpan.FromMinutes(1) };
        string locked = TestArea.Write(pcs.Source, "verrouillé.docx", "contenu");
        using var holder = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        pcs.Pair();
        pcs.Begin();
        TwoPcs.Until(() => pcs.New.Phase == TransferPhase.Copying, "début de la copie");
        // Chaque envoi traîne un peu, au hasard, entre la lecture de l'état et son départ.
        pcs.New.StatusRead = () => Thread.Sleep(Random.Shared.Next(8));
        using var stop = new CancellationTokenSource();
        var sender = new Thread(() =>
        {
            while (!stop.IsCancellationRequested) pcs.New.SendStatus(force: false);
        });
        sender.Start();
        try
        {
            for (int i = 0; i < 15; i++)
            {
                pcs.New.Pause();
                TwoPcs.Until(() => pcs.New.Phase == TransferPhase.Paused, "pause");
                TwoPcs.Until(() => pcs.Old.Status!.Phase == TransferPhase.Paused, "pause vue par l'ancien PC, cycle " + i, seconds: 5);
                Thread.Sleep(20);
                Assert.Equal(TransferPhase.Paused, pcs.Old.Status!.Phase);
                pcs.New.Resume();
                TwoPcs.Until(() => pcs.New.Phase == TransferPhase.Copying, "reprise");
            }
        }
        finally
        {
            stop.Cancel();
            sender.Join();
        }
    }
}

public class SessionPauseTests : SessionTestBase
{
    [Fact]
    public void Pause_et_reprise_depuis_les_deux_PC()
    {
        using var pcs = WithData(largeMb: 40);
        pcs.Pair();
        pcs.Begin();
        TwoPcs.Until(() => pcs.New.Progress.DoneBytes > 5_000_000, "début de la copie");
        pcs.Ask(CommandKind.Pause, () => pcs.New.Phase == TransferPhase.Paused && pcs.Old.Status!.Phase == TransferPhase.Paused);
        long forwarded = pcs.Cable.Forwarded;
        Thread.Sleep(400);
        Assert.InRange(pcs.Cable.Forwarded - forwarded, 0, 20_000); // Seulement les signes de vie.
        Assert.InRange(pcs.New.Progress.Fraction, 0.03, 0.99);

        pcs.New.Resume();
        TwoPcs.Until(() => pcs.New.Progress.DoneBytes > 20_000_000, "reprise");
        pcs.New.Pause();
        pcs.New.Resume(); // Clic impatient : la reprise attend la fin de la mise en pause.
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

}

public class SessionRestartTests : SessionTestBase
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Redemarrage_d_un_PC_ou_des_deux_sans_refaire_l_association(bool restartNew, bool restartOld)
    {
        using var pcs = WithData(largeMb: 40);
        pcs.Pair();
        pcs.Begin();
        TwoPcs.Until(() => pcs.New.Progress.Fraction > 0.4, "40 %");
        if (restartOld) pcs.Old.Dispose();
        if (restartNew) pcs.Host.Dispose();
        long done = 0;
        if (restartNew)
        {
            pcs.StartNew();
            Assert.Contains(pcs.New.Phase, new[] { TransferPhase.Copying, TransferPhase.Checking });
            done = pcs.New.Progress.DoneBytes;
            Assert.True(pcs.New.Progress.Fraction > 0.2, $"Reparti de {pcs.New.Progress.Fraction:P0}");
        }
        if (restartOld)
        {
            pcs.StartOld();
            Assert.True(pcs.Old.HasStarted);
        }
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

    [Fact]
    public void Une_pause_survit_au_redemarrage()
    {
        using var pcs = WithData(largeMb: 40);
        pcs.Pair();
        pcs.Begin();
        TwoPcs.Until(() => pcs.New.Progress.DoneBytes > 5_000_000, "début de la copie");
        pcs.New.Pause();
        TwoPcs.Until(() => pcs.New.Phase == TransferPhase.Paused, "pause");
        pcs.Host.Dispose();
        pcs.StartNew();
        TwoPcs.Until(() => pcs.New.IsConnected, "reconnexion");
        Thread.Sleep(200);
        Assert.Equal(TransferPhase.Paused, pcs.New.Phase);
        pcs.New.Resume();
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

}

public class SessionTroubleTests : SessionTestBase
{
    [Fact]
    public void Disque_plein_arret_propre_puis_reprise()
    {
        using var pcs = WithData(largeMb: 40);
        pcs.Disk.Capacity = 20_000_000;
        pcs.FakeDrives = [new LocalDrive(Path.GetPathRoot(pcs.NewProfile)!, "", 1L << 40, 1L << 41)];
        pcs.Pair();
        pcs.Begin();
        TwoPcs.Until(() => pcs.Old.Status?.Phase == TransferPhase.DiskFull, "disque plein signalé à l'ancien PC");
        Assert.Equal(TransferPhase.DiskFull, pcs.New.Phase);
        // Tout fichier portant son nom définitif est complet et exact.
        var source = FolderSnapshot.Take(pcs.Source);
        foreach (var (name, item) in FolderSnapshot.Take(pcs.Destination).Items)
            if (!item.IsDirectory && !PartialNames.IsPartial(LongPath.NameOf(name))) Assert.Equal(source.Items[name].Sha256, item.Sha256);
        pcs.Disk.Capacity = long.MaxValue;
        pcs.Ask(CommandKind.Resume, () => pcs.New.Phase != TransferPhase.DiskFull);
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

    [Fact]
    public void Pas_assez_de_place_le_transfert_ne_commence_pas()
    {
        using var pcs = WithData(smallFiles: 50, largeMb: 5);
        string drive = Path.GetPathRoot(pcs.NewProfile)!;
        long needed = FolderSnapshot.Take(pcs.Source, withHashes: false).Items.Values.Sum(i => i.Size);
        // La place suffit tout juste, mais sans la marge de 10 %.
        pcs.FakeDrives = [new LocalDrive(drive, "", needed + 1000, 1L << 41)];
        pcs.Pair();
        pcs.Begin();
        TwoPcs.Until(() => pcs.Old.Problem is not null, "refus");
        Assert.Equal(new StartProblem(StartProblemKind.NotEnoughSpace, drive), pcs.Old.Problem);
        Assert.False(pcs.Old.HasStarted);
        Assert.Equal(TransferPhase.WaitingForChoice, pcs.New.Phase);
        Assert.Empty(Directory.GetFiles(pcs.NewProfile, "*", SearchOption.AllDirectories));

        pcs.Begin(otherDrive: @"Q:\");
        TwoPcs.Until(() => pcs.Old.Problem?.Kind == StartProblemKind.UnknownDrive, "disque inconnu refusé");

        pcs.FakeDrives = [new LocalDrive(drive, "", needed * 2, 1L << 41)];
        pcs.Begin();
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

    [Fact]
    public void Fichier_verrouille_dans_le_rapport_puis_reessaye()
    {
        using var pcs = WithData(smallFiles: 20, largeMb: 0);
        string locked = TestArea.Write(pcs.Source, @"Divers\verrouillé.docx", "contenu important");
        pcs.Pair();
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            pcs.Begin();
            pcs.UntilFinished();
            var failure = Assert.Single(pcs.New.Journal!.ReadFailures());
            Assert.Equal((Reason.Locked, @"Divers\verrouillé.docx"), (failure.Reason, failure.Path));
            Assert.Equal(1, pcs.Old.Status!.Progress.FailedFiles);
        }
        pcs.Ask(CommandKind.RetryErrors, () => pcs.New.Phase == TransferPhase.Finished && pcs.New.Progress.FailedFiles == 0);
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

    [Fact]
    public void Abandon_retire_les_fichiers_commences_et_garde_les_complets()
    {
        using var pcs = WithData(largeMb: 60);
        pcs.Pair();
        pcs.Begin();
        TwoPcs.Until(() => pcs.New.Progress.Fraction > 0.3, "30 %");
        pcs.New.Finish(completed: false);
        var source = FolderSnapshot.Take(pcs.Source);
        var copied = FolderSnapshot.Take(pcs.Destination).Items.Where(i => !i.Value.IsDirectory).ToList();
        Assert.NotEmpty(copied);
        Assert.All(copied, c => Assert.Equal(source.Items[c.Key].Sha256, c.Value.Sha256));
        Assert.Empty(Directory.GetFileSystemEntries(pcs.NewFiles.Folder));
    }

    [Fact]
    public async Task Mesure_de_vitesse_et_duree_estimee()
    {
        using var pcs = WithData(smallFiles: 5, largeMb: 0);
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null, "présentations");
        double? speed = await pcs.Old.MeasureSpeedAsync();
        Assert.InRange(speed!.Value, 1_000_000, 20_000_000_000);
        // 400 Go à 110 Mo/s : environ une heure. Les très petits fichiers comptent aussi.
        Assert.InRange(DurationEstimate.For(1000, 400_000_000_000, 110_000_000).TotalMinutes, 60, 62);
        Assert.InRange(DurationEstimate.For(500_000, 1_000_000_000, 110_000_000).TotalMinutes, 13, 18);
    }

}

public class SessionAttackTests : SessionTestBase
{
    [Fact]
    public void Une_liste_malveillante_n_ecrit_rien_en_dehors()
    {
        using var pcs = WithData(smallFiles: 5, largeMb: 0);
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null, "présentations");
        // L'ancien PC est remplacé par un programme piégé, qui connaît l'association.
        pcs.Old.Dispose();
        var saved = ProtectedFile.Load<SavedSession>(pcs.OldFiles.Association)!;
        var path = new NetworkPath(pcs.Network.Adapters()[0], IPAddress.Loopback, LinkKind.Loopback, 0);
        PeerConnection Open(ConnectionKind kind) => OldPcConnector.Open([path], pcs.Host.Port, saved.Me, saved.PeerFingerprint, kind, saved.SessionId, default);
        var lists = new BlockingCollection<SendList>();
        ControlChannel Talk()
        {
            var channel = new ControlChannel(Open(ConnectionKind.Control), pcs.Timings);
            channel.Received += m => { if (m is SendList l) lists.Add(l); };
            channel.Start();
            return channel;
        }

        string[] traps = [@"..\..\evade.txt", @"C:\Windows\evade.txt", @"\\serveur\partage\evade.txt", @"a\..\..\..\evade.txt", "ok.txt:flux", @"\evade.txt", "NUL", @"a/../../evade.txt", ""];
        using (var first = Talk())
        {
            first.Send(new StartTransfer([new ChosenRoot(1, RootKind.Documents, @"..\..\x", @"C:\x", traps.Length, 10, null)]));
            Assert.True(lists.TryTake(out _, 5000));
            // Un élément d'un ensemble jamais choisi : la liaison est coupée, rien n'est retenu.
            first.Send([new ManifestFile(500, 77, "x", 1, 1, 1, 0)]);
            TwoPcs.Until(() => !first.IsOpen, "liaison coupée");
            Assert.Equal(0, pcs.New.Journal!.ReadTotals().Files);
        }

        using var second = Talk();
        Assert.True(lists.TryTake(out _, 5000));
        second.Send([new ManifestDirectory(1, 1, @"..\dossier-evade", 1, 1, 16)]);
        second.Send(traps.Select((t, i) => new ManifestFile(i + 1, 1, t, 1, 1, 1, 0)).ToList());
        second.Send(new ListComplete(1, 0, traps.Length, traps.Length));
        TwoPcs.Until(() => pcs.New.Phase == TransferPhase.Copying, "début");
        using var lane = Open(ConnectionKind.Data);
        // « NUL » est un nom gérable (il devient « NUL_ ») : il reste en attente de contenu. Tous les autres sont refusés.
        TwoPcs.Until(() => pcs.New.Journal!.ReadFailures().Count == traps.Length - 1, "refus");
        Assert.All(pcs.New.Journal!.ReadFailures(), f => Assert.Equal(Reason.UnsafePath, f.Reason));
        Assert.DoesNotContain(FolderSnapshot.Take(pcs.Area.Root, withHashes: false).Items.Keys, k => k.Contains("evade"));
    }

}

public class SessionPathTests : SessionTestBase
{
    [Fact]
    public void Le_cable_branche_en_cours_de_route_prend_le_relais_du_Wi_Fi()
    {
        using var probe = DiscoveryProtocol.Bind(IPAddress.Loopback, 0);
        int udp = ((IPEndPoint)probe.LocalEndPoint!).Port;
        probe.Dispose();
        using var pcs = WithData(largeMb: 40);
        var network = new PluggableNetwork(udp);
        pcs.Network = network;
        pcs.Discovery = new DiscoveryClient(network);
        pcs.Discovery.Start();
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null, "présentations");
        Assert.Equal(LinkKind.WiFi, pcs.Old.Path!.Local.Kind);
        using var ethernet = new Cable(pcs.Host.Port, "127.0.1.1", pcs.Host.Port);
        pcs.Begin();
        TwoPcs.Until(() => pcs.New.Progress.DoneBytes > 2_000_000, "début de la copie");
        pcs.Old.Ask(CommandKind.Pause);
        network.CablePlugged = true;
        TwoPcs.Until(() => pcs.Old.Path?.Local.Kind == LinkKind.Ethernet, "passage au câble", 20);
        pcs.New.Resume();
        TwoPcs.Until(() => ethernet.Forwarded > 1_000_000, "données par le câble");
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

    /// <summary>Adresse retrouvée après un redémarrage : la recherche confirme ensuite le même chemin, sans changer de liaison.</summary>
    [Fact]
    public void La_meme_liaison_n_est_pas_refaite_quand_on_apprend_sa_nature()
    {
        using var probe = DiscoveryProtocol.Bind(IPAddress.Loopback, 0);
        int udp = ((IPEndPoint)probe.LocalEndPoint!).Port;
        probe.Dispose();
        using var pcs = WithData(20, 1);
        pcs.Network = new PluggableNetwork(udp);
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null, "présentations");
        pcs.Old.Dispose();

        pcs.Discovery = new DiscoveryClient(pcs.Network);
        pcs.StartOld();
        TwoPcs.Until(() => pcs.Old.Path is { RemoteKind: LinkKind.Loopback }, "nature de la liaison");
        int cuts = 0;
        pcs.New.Changed += () =>
        {
            if (!pcs.New.IsConnected) Interlocked.Increment(ref cuts);
        };
        pcs.Discovery.Start();
        TwoPcs.Until(() => pcs.Discovery.Found.Count == 1, "recherche");
        Thread.Sleep(1500); // Largement de quoi changer de liaison, si elle semblait meilleure.
        Assert.Equal(0, cuts);
        Assert.True(pcs.Old.IsConnected);
    }

    private sealed class PluggableNetwork(int udp) : INetworkView
    {
        public volatile bool CablePlugged;
        public IPAddress ListenAddress => IPAddress.Loopback;
        public int TcpPort => 0;
        public int UdpPort => udp;

        public IReadOnlyList<LocalAdapter> Adapters()
        {
            var wifi = new LocalAdapter("Wi-Fi", IPAddress.Loopback, 24, LinkKind.WiFi, 300_000_000);
            return CablePlugged ? [wifi, new LocalAdapter("Ethernet", IPAddress.Parse("127.0.1.1"), 24, LinkKind.Ethernet, 1_000_000_000)] : [wifi];
        }
    }
}
