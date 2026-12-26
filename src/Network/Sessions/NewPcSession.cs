using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Platform;
using PcSwitch.Core.Report;

namespace PcSwitch.Network.Sessions;

/// <summary>
/// Le transfert, vu du nouveau PC : reçoit les choix et la liste, fait tourner le moteur de copie, tient l'ancien PC au courant.
/// Tout ce qui compte est dans le journal : fermer l'application, redémarrer ou perdre le réseau ne fait rien recommencer.
/// </summary>
public sealed class NewPcSession : IDisposable
{
    private const string StageKey = "etape", StageList = "liste", StageCopy = "copie";
    private const string PausedKey = "en_pause";

    /// <summary>Éléments que l'utilisateur n'a pas cochés, gardés dans le journal pour le rapport.</summary>
    public const string NotChosenKey = "non_coches";

    private const long NoticeableSpace = 100L * 1024 * 1024;

    private readonly SavedSession _saved;
    private readonly SessionFiles _files;
    private readonly DestinationPlanner _planner;
    private readonly TransferOptions _options;
    private readonly SessionTimings _timings;
    private readonly DestinationFileSystem _disk;
    private readonly Func<PeerConnection, NewPcHello> _describe;
    private readonly LanePool _lanes;
    private readonly Timer _statusTimer;
    private readonly Lock _gate = new();
    private readonly Lock _statusGate = new();

    private ControlChannel? _channel;
    private TransferJournal? _journal;
    private ReceiverEngine? _engine;
    private HashSet<int> _rootIds = [];
    private long _onlineOnly, _unreadable;
    private Thread? _engineThread;
    private CancellationTokenSource? _pause;
    private TransferPhase _phase = TransferPhase.WaitingForChoice;
    private TransferPhase _lastSent = TransferPhase.WaitingForChoice;
    private long _lastSentAt;
    private bool _resumeRequested, _listAskedAgain, _disposed;
    private int _runs;
    private NewPcHello? _announced;
    private long _lookedAt;
    private int _looking;

    /// <param name="describe">Présentation de ce PC (nom, disques, batterie…), refaite à chaque connexion.</param>
    public NewPcSession(SavedSession saved, SessionFiles files, DestinationPlanner planner, TransferOptions options, SessionTimings timings,
        Func<PeerConnection, NewPcHello> describe, DestinationFileSystem? disk = null)
    {
        _saved = saved;
        _files = files;
        _planner = planner;
        _options = options;
        _timings = timings;
        _disk = disk ?? new DestinationFileSystem();
        _describe = describe;
        _lanes = new LanePool(count => Channel?.Send(new Lanes(count)));
        _statusTimer = new Timer(_ =>
        {
            SendStatus(force: false);
            AnnounceChanges();
        });
        if (File.Exists(files.Journal)) Reload();
    }

    /// <summary>Quelque chose d'important a changé (étape, connexion). La progression se lit avec <see cref="Progress"/>.</summary>
    public event Action? Changed;

    /// <summary>L'ancien PC a mis fin au transfert.</summary>
    public event Action<bool>? PeerFinished;

    /// <summary>Appelé entre la lecture de l'état et son envoi. Réservé aux tests.</summary>
    internal Action? StatusRead { get; set; }

    public string PeerName => _saved.PeerName;
    public OldPcHello? Peer { get; private set; }

    private ControlChannel? Channel
    {
        get { lock (_gate) return _channel; }
    }

    public bool IsConnected => Channel is { IsOpen: true };

    /// <summary>Chemin utilisé en ce moment, ou null si la liaison est perdue.</summary>
    public NetworkPath? Path => Channel is { IsOpen: true } c ? c.Connection.Path : null;

    public TransferPhase Phase
    {
        get
        {
            lock (_gate) return _phase == TransferPhase.Copying && _engine?.Phase == EnginePhase.Recovering ? TransferPhase.Checking : _phase;
        }
    }

    public TransferSnapshot Progress
    {
        get
        {
            lock (_gate)
                return (_engine?.Snapshot() ?? new TransferSnapshot()) with { OnlineOnlyFiles = _onlineOnly, UnreadableItems = _unreadable };
        }
    }

    /// <summary>Nombre de copies lancées depuis l'ouverture : change quand des erreurs ont été réessayées.</summary>
    public int Runs => Volatile.Read(ref _runs);

    /// <summary>Le journal, pour le bilan et le rapport. Null tant que rien n'a été choisi.</summary>
    public TransferJournal? Journal
    {
        get { lock (_gate) return _journal; }
    }

    /// <summary>Démarre les tâches de fond, et reprend la copie là où elle en était.</summary>
    public void Start()
    {
        _statusTimer.Change(_timings.StatusEvery, _timings.StatusEvery);
        lock (_gate)
            if (_phase == TransferPhase.Copying) StartEngine();
        Notify();
    }

    /// <summary>Tout est déjà copié, sans erreur à réessayer : il ne reste que les logiciels et le bilan, et l'ancien PC ne sert plus.</summary>
    public static bool NeedsOnlyItsEnd(SessionFiles files)
    {
        if (!File.Exists(files.Journal)) return false;
        try
        {
            using var journal = TransferJournal.Open(files.Journal);
            if (journal.GetMeta(StageKey) != StageCopy) return false;
            var totals = journal.ReadTotals();
            return totals.FinishedFiles >= totals.Files && totals.FailedFiles == 0;
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidDataException)
        {
            // La reprise normale saura quoi en faire.
            Log.Write("Lecture du journal", e);
            return false;
        }
    }

    private void Reload()
    {
        try
        {
            var journal = TransferJournal.Open(_files.Journal);
            string? stage = journal.GetMeta(StageKey);
            if (stage is not (StageList or StageCopy))
            {
                // Arrêt pendant la toute première écriture : rien n'avait commencé.
                journal.Dispose();
                TransferJournal.Delete(_files.Journal);
                return;
            }
            Adopt(journal);
            if (stage == StageList)
            {
                _phase = TransferPhase.ReceivingList;
                return;
            }
            CountSetAside(journal);
            var totals = journal.ReadTotals();
            _phase = totals.FinishedFiles >= totals.Files ? TransferPhase.Finished
                : journal.GetMeta(PausedKey) == "1" ? TransferPhase.Paused : TransferPhase.Copying;
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidDataException)
        {
            // Journal illisible (disque abîmé) : on le met de côté. L'ancien PC renverra sa liste, et les fichiers
            // déjà copiés seront reconnus à leur empreinte.
            Log.Write("Journal illisible, mis de côté", e);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            string aside = _files.Journal + ".abime";
            TransferJournal.Delete(aside);
            File.Move(_files.Journal, aside);
            TransferJournal.Delete(_files.Journal);
        }
    }

    private void Adopt(TransferJournal journal)
    {
        _journal = journal;
        _rootIds = [.. journal.ReadRoots().Select(r => r.Id)];
        _engine = new ReceiverEngine(journal, _options, _disk);
    }

    /// <summary>Ce que l'analyse a écarté : l'ancien PC doit le savoir aussi pour ne pas annoncer que tout est copié.</summary>
    private void CountSetAside(TransferJournal journal)
    {
        var skipped = journal.CountSkipped();
        _onlineOnly = skipped.GetValueOrDefault(Reason.OnlineOnly);
        _unreadable = skipped.Where(s => Reasons.IsError(s.Key)).Sum(s => s.Value);
    }

    // ---- Connexions ----

    /// <summary>L'ancien PC vient d'ouvrir une connexion (déjà authentifiée).</summary>
    public void OnConnected(PeerConnection connection)
    {
        if (connection.Kind == ConnectionKind.Data)
        {
            _lanes.Add(connection.Stream);
            return;
        }

        var channel = new ControlChannel(connection, _timings);
        channel.Received += m => OnMessage(channel, m);
        channel.DirectoriesReceived += d => OnPage(channel, d, x => x.RootId, (j, rows) => j.AddDirectories(rows));
        channel.SkippedReceived += s => OnPage(channel, s, x => x.RootId, (j, rows) => j.AddSkipped(rows));
        channel.FilesReceived += f => OnPage(channel, f, x => x.RootId, (j, rows) => j.AddFiles(rows));
        channel.Closed += OnClosed;
        channel.OtherSigns = () => _lanes.LastReceived;

        ControlChannel? previous;
        bool listMissing;
        lock (_gate)
        {
            if (_disposed)
            {
                connection.Dispose();
                return;
            }
            previous = _channel;
            _channel = channel;
            listMissing = _phase == TransferPhase.ReceivingList;
        }
        Log.Write($"Liaison établie avec {connection.Path.Remote} par {connection.Path.Local.Name} ({connection.Path.Local.Kind})" + (previous is null ? "" : ", à la place de la précédente"));
        // L'ancien PC a changé de chemin ou s'est reconnecté : ses anciens flux ne servent plus.
        previous?.Dispose();
        _lanes.DropAll();

        // Les signes de vie partent tout de suite, et la copie reprend : se présenter peut prendre du temps (disque externe
        // endormi), et l'ancien PC croirait sinon la liaison perdue, à chaque nouvel essai.
        channel.Start();
        lock (_gate)
        {
            if (listMissing) AskForList(channel);
            if (_lanes.Target > 0) channel.Send(new Lanes(_lanes.Target));
        }
        SendStatus(force: true);
        Notify();
        Introduce(channel);
    }

    /// <summary>
    /// Présente ce PC à l'ancien, qui ne peut rien commencer sans cela. Un disque qui ne répond pas ne doit donc pas retenir
    /// ce message : il part avec ce qu'on sait, et <see cref="AnnounceChanges"/> enverra le reste.
    /// </summary>
    private void Introduce(ControlChannel channel)
    {
        var path = channel.Connection.Path;
        NewPcHello? hello = null;
        try
        {
            var reading = Task.Factory.StartNew(() => _describe(channel.Connection), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (reading.Wait(_timings.IntroduceWithin)) hello = reading.Result;
            else Log.Write($"Ce PC n'a pas fini de lire ses disques après {_timings.IntroduceWithin.TotalSeconds:0} s : présentation incomplète");
        }
        catch (AggregateException e)
        {
            Log.WriteRepeated("Présentation de ce PC", e.InnerException ?? e);
        }
        hello ??= (Volatile.Read(ref _announced) ?? new NewPcHello(Environment.MachineName, path.Local.Kind, path.Local.BitsPerSecond, false, _saved.NewPcId, [], [], default))
            with { Link = path.Local.Kind, LinkSpeed = path.Local.BitsPerSecond };
        Volatile.Write(ref _announced, hello);
        channel.Send(hello with { Phase = Phase });
    }

    private void OnClosed(ControlChannel channel)
    {
        lock (_gate)
        {
            if (_channel != channel) return;
            _channel = null;
        }
        // Les flux de données ne surveillent pas eux-mêmes la liaison : ils vivent et meurent avec celle-ci.
        _lanes.DropAll();
        Notify();
    }

    private void OnMessage(ControlChannel channel, Message message)
    {
        if (Channel != channel) return;
        switch (message)
        {
            case OldPcHello hello:
                Peer = hello with { Name = PeerNames.Clean(hello.Name) };
                Notify();
                break;
            case StartTransfer start:
                Begin(channel, start);
                break;
            case ListComplete complete:
                FinishList(channel, complete);
                break;
            case Command { Kind: CommandKind.Pause }:
                Pause();
                break;
            case Command { Kind: CommandKind.Resume }:
                Resume();
                break;
            case Command { Kind: CommandKind.RetryErrors }:
                RetryErrors();
                break;
            case Farewell farewell:
                PeerFinished?.Invoke(farewell.Completed);
                break;
        }
    }

    // ---- Choix et liste ----

    private void Begin(ControlChannel channel, StartTransfer request)
    {
        lock (_gate)
        {
            if (_phase != TransferPhase.WaitingForChoice)
            {
                // Demande répétée après une coupure : elle est déjà prise en compte.
                if (_phase == TransferPhase.ReceivingList) AskForList(channel);
                return;
            }
            CheckRequest(request);
            if (TryPrepare(request, channel.Connection) is { } problem)
            {
                channel.Send(problem);
                return;
            }
            _phase = TransferPhase.ReceivingList;
            AskForList(channel);
        }
        Notify();
    }

    /// <summary>L'application n'envoie jamais une telle demande : la liaison est coupée.</summary>
    private static void CheckRequest(StartTransfer request)
    {
        var roots = request.Roots;
        if (roots is not { Count: > 0 and <= 5000 } || roots.Select(r => r.Id).Distinct().Count() != roots.Count
            || roots.Any(r => !Enum.IsDefined(r.Kind) || r.Files < 0 || r.Bytes < 0 || r.Label is null || r.OriginalPath is null))
            throw new IOException("Demande de transfert invalide.");
    }

    /// <summary>
    /// Un échec imprévu est expliqué à l'ancien PC. Le laisser remonter couperait la liaison ; l'ancien PC, une fois revenu,
    /// répéterait sa demande, et ainsi de suite sans fin.
    /// </summary>
    private StartProblem? TryPrepare(StartTransfer request, PeerConnection connection)
    {
        try
        {
            return Prepare(request, connection);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Write("Préparation du transfert", e);
            return new StartProblem(IoErrors.IsDiskFull(e) ? StartProblemKind.NotEnoughSpace : StartProblemKind.CannotWrite, _files.Folder);
        }
    }

    /// <summary>Choisit les emplacements, vérifie la place et le droit d'écrire, puis crée le journal.</summary>
    private StartProblem? Prepare(StartTransfer request, PeerConnection connection)
    {
        var roots = request.Roots;
        // Steam ouvert modifierait ses fichiers pendant qu'on les copie.
        if (roots.Any(r => r.Kind == RootKind.SteamGame) && _describe(connection).Steam is { IsRunning: true }) return new StartProblem(StartProblemKind.SteamOpen, "");

        var drives = ReadDrives();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var places = new List<(ChosenRoot Root, string Path)>();
        foreach (var root in roots)
        {
            if (root.OtherDrive is not null && !drives.Any(d => d.Root.Equals(root.OtherDrive, StringComparison.OrdinalIgnoreCase)))
                return new StartProblem(StartProblemKind.UnknownDrive, PeerNames.Clean(root.OtherDrive));
            places.Add((root, _planner.Place(root.Kind, root.Label, root.OriginalPath, root.OtherDrive, taken).Path));
        }

        try
        {
            foreach (var group in places.GroupBy(p => System.IO.Path.GetPathRoot(LongPath.Normalize(p.Path))!, StringComparer.OrdinalIgnoreCase))
            {
                long free = drives.FirstOrDefault(d => d.Root.Equals(group.Key, StringComparison.OrdinalIgnoreCase))?.Free ?? _disk.GetFreeBytes(group.Key);
                if (!DestinationPlanner.Fits(group.Sum(p => p.Root.Bytes), free)) return new StartProblem(StartProblemKind.NotEnoughSpace, group.Key);
            }
        }
        catch (IOException e)
        {
            Log.Write("Lecture de l'espace libre", e);
            return new StartProblem(StartProblemKind.CannotWrite, places[0].Path);
        }

        foreach (string path in places.Select(p => p.Path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Windows peut interdire l'écriture dans certains dossiers (« accès contrôlé aux dossiers ») : mieux vaut le savoir tout de suite.
            string probe = LongPath.Combine(path, PartialNames.For("essai", 0));
            try
            {
                _disk.CreateDirectory(path);
                _disk.CreatePartial(probe).Dispose();
                _disk.DeletePartial(probe);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write("Essai d'écriture", e);
                return new StartProblem(IoErrors.IsDiskFull(e) ? StartProblemKind.NotEnoughSpace : StartProblemKind.CannotWrite, path);
            }
        }

        var journal = TransferJournal.Create(_files.Journal);
        try
        {
            journal.SaveRoots(places.Select(p => new TransferRoot(p.Root.Id, p.Root.Kind, p.Root.Label, p.Root.OriginalPath, p.Root.Files, p.Root.Bytes)));
            foreach (var (root, path) in places) journal.SaveDestination(root.Id, path);
            journal.SetMeta(NotChosenKey, System.Text.Json.JsonSerializer.Serialize(request.NotChosen ?? []));
            new FinalSteps(journal).Prepare(request.Software, request.Wallpaper);
            journal.SetMeta(StageKey, StageList);
            Adopt(journal);
        }
        catch
        {
            // Rien n'a commencé : le prochain essai repartira d'un journal neuf.
            _journal = null;
            journal.Dispose();
            throw;
        }
        _listAskedAgain = false;
        return null;
    }

    /// <summary>Si Windows ne donne pas la liste des disques, la place est demandée pour chaque emplacement.</summary>
    private IReadOnlyList<LocalDrive> ReadDrives()
    {
        try
        {
            return _planner.ReadDrives();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.WriteRepeated("Lecture des disques", e);
            return [];
        }
    }

    private void AskForList(ControlChannel channel) =>
        channel.Send(new SendList(_journal!.LastDirectoryId, _journal.LastSkippedId, _journal.LastFileId));

    private void OnPage<T>(ControlChannel channel, IReadOnlyList<T> rows, Func<T, int> rootOf, Action<TransferJournal, IReadOnlyList<T>> save)
    {
        TransferJournal journal;
        lock (_gate)
        {
            if (_channel != channel || _phase != TransferPhase.ReceivingList) return;
            journal = _journal!;
        }
        if (rows.Any(r => !_rootIds.Contains(rootOf(r)))) throw new IOException("La liste contient un élément qui n'a pas été choisi.");
        save(journal, rows);
    }

    private void FinishList(ControlChannel channel, ListComplete complete)
    {
        lock (_gate)
        {
            if (_channel != channel || _phase != TransferPhase.ReceivingList) return;
            var received = _journal!.CountList();
            if (received != (complete.Directories, complete.Skipped, complete.Files, complete.Bytes))
            {
                Log.Write($"Liste incomplète : reçu {received}, attendu {complete}.");
                if (_listAskedAgain) throw new IOException("La liste reçue reste incomplète.");
                _listAskedAgain = true;
                channel.Send(new SendList(0, 0, 0));
                return;
            }
            CountSetAside(_journal);
            _journal.SetMeta(StageKey, StageCopy);
            StartEngine();
        }
        Notify();
    }

    // ---- Copie ----

    /// <summary>À appeler sous le verrou.</summary>
    private void StartEngine()
    {
        if (_engineThread is not null || _disposed) return;
        var engine = _engine!;
        var pause = _pause = new CancellationTokenSource();
        _phase = TransferPhase.Copying;
        _runs++;
        _journal!.SetMeta(PausedKey, "0");
        _lanes.Open();
        _engineThread = new Thread(() => RunEngine(engine, pause.Token)) { IsBackground = true, Name = "PC Switch - moteur" };
        _engineThread.Start();
    }

    private void RunEngine(ReceiverEngine engine, CancellationToken ct)
    {
        EngineOutcome outcome;
        try
        {
            outcome = engine.Run(_lanes, ct);
        }
        catch (Exception e)
        {
            // Le journal lui-même ne répond plus. Rien n'est perdu : l'utilisateur pourra reprendre.
            Log.Write("Arrêt du moteur", e);
            outcome = IoErrors.IsDiskFull(e) ? EngineOutcome.DiskFull : EngineOutcome.DestinationLost;
        }
        _lanes.Close();
        lock (_gate)
        {
            _engineThread = null;
            _phase = outcome switch
            {
                EngineOutcome.Completed => TransferPhase.Finished,
                EngineOutcome.DiskFull => TransferPhase.DiskFull,
                EngineOutcome.DestinationLost => TransferPhase.DestinationLost,
                _ => TransferPhase.Paused,
            };
            bool resume = _resumeRequested && _phase == TransferPhase.Paused;
            _resumeRequested = false;
            if (resume) StartEngine();
        }
        SendStatus(force: true);
        Notify();
    }

    public void Pause()
    {
        lock (_gate)
        {
            _resumeRequested = false;
            if (_phase != TransferPhase.Copying || _engineThread is null) return;
            _phase = TransferPhase.Pausing;
            _journal!.SetMeta(PausedKey, "1");
            _pause!.Cancel();
        }
        SendStatus(force: true);
        Notify();
    }

    /// <summary>Reprend après une pause, un disque plein ou un disque débranché.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (_phase == TransferPhase.Pausing) _resumeRequested = true;
            else if (_phase is TransferPhase.Paused or TransferPhase.DiskFull or TransferPhase.DestinationLost) StartEngine();
            else return;
        }
        SendStatus(force: true);
        Notify();
    }

    /// <summary>« Réessayer les erreurs » : seuls les fichiers en échec sont redemandés.</summary>
    public void RetryErrors()
    {
        lock (_gate)
        {
            if (_phase != TransferPhase.Finished || _journal!.RetryFailed() == 0) return;
            StartEngine();
        }
        SendStatus(force: true);
        Notify();
    }

    internal void SendStatus(bool force)
    {
        // Un envoi à la fois : sinon « copie en cours », préparé juste avant la fin, pourrait partir après « terminé »
        // et rester affiché sur l'ancien PC.
        lock (_statusGate)
        {
            var channel = Channel;
            if (channel is null) return;
            var phase = Phase;
            bool moving = phase is TransferPhase.Checking or TransferPhase.Copying or TransferPhase.Pausing or TransferPhase.ReceivingList;
            long now = Environment.TickCount64;
            if (!force && !moving && phase == _lastSent && now - _lastSentAt < _timings.RepeatStatus.TotalMilliseconds) return;
            _lastSent = phase;
            _lastSentAt = now;
            StatusRead?.Invoke();
            channel.Send(new Status(phase, Progress));
        }
    }

    /// <summary>Tant que l'utilisateur choisit, l'ancien PC doit connaître la place réellement libre ici, et l'état de Steam.</summary>
    private void AnnounceChanges()
    {
        long now = Environment.TickCount64;
        if (Phase != TransferPhase.WaitingForChoice || Channel is not { } channel || now - Interlocked.Read(ref _lookedAt) < _timings.RepeatStatus.TotalMilliseconds) return;
        // Un disque endormi peut mettre plusieurs secondes à répondre : une seule lecture à la fois.
        if (Interlocked.Exchange(ref _looking, 1) != 0) return;
        try
        {
            Interlocked.Exchange(ref _lookedAt, now);
            var current = _describe(channel.Connection);
            if (Volatile.Read(ref _announced) is { } known && SameDrives(known.Drives, current.Drives) && known.Places.SequenceEqual(current.Places) && SameSteam(known.Steam, current.Steam)) return;
            Volatile.Write(ref _announced, current);
            channel.Send(new NewPcChanged(current.Drives, current.Places, current.Steam));
        }
        catch (Exception e)
        {
            // Simple information, redemandée dans quelques secondes : aucune erreur ici ne doit arrêter l'application.
            Log.WriteRepeated("Lecture des disques", e);
        }
        finally
        {
            Volatile.Write(ref _looking, 0);
        }
    }

    private static bool SameDrives(IReadOnlyList<DriveSpace> a, IReadOnlyList<DriveSpace> b) =>
        a.Count == b.Count && a.All(d => b.Any(o => o.Root == d.Root && Math.Abs(o.Free - d.Free) < NoticeableSpace));

    private static bool SameSteam(SteamState? a, SteamState? b) =>
        a is null || b is null ? a == b : (a.IsInstalled, a.IsRunning) == (b.IsInstalled, b.IsRunning) && a.Games.SequenceEqual(b.Games);

    private void Notify() => Changed?.Invoke();

    // ---- Fin ----

    /// <summary>
    /// Fin du transfert, ou abandon : prévient l'ancien PC et efface l'association et le journal.
    /// Les fichiers déjà copiés restent ; ceux qui étaient commencés sont retirés.
    /// </summary>
    /// <param name="beforeCleanup">Dernière occasion de lire le journal (bilan, rapport), une fois la copie arrêtée.</param>
    public void Finish(bool completed, Action<TransferJournal>? beforeCleanup = null)
    {
        StopEngine();
        if (Journal is { } journal) beforeCleanup?.Invoke(journal);
        var channel = Channel;
        channel?.Send(new Farewell(completed));
        channel?.CloseGently(TimeSpan.FromSeconds(3));
        try
        {
            if (Phase != TransferPhase.Finished) _engine?.DiscardUnfinished();
        }
        catch (Exception e)
        {
            Log.Write("Nettoyage des fichiers commencés", e);
        }
        Dispose();
        _files.DeleteAll();
    }

    private void StopEngine()
    {
        Thread? thread;
        lock (_gate)
        {
            _resumeRequested = false;
            thread = _engineThread;
            _pause?.Cancel();
        }
        thread?.Join();
    }

    /// <summary>Ferme proprement : la reprise se fera exactement au même endroit.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _statusTimer.Dispose();
        StopEngine();
        Channel?.Dispose();
        _lanes.DropAll();
        lock (_gate)
        {
            _engine?.Dispose();
            _journal?.Dispose();
        }
    }
}
