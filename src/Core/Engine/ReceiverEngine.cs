using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Platform;

namespace PcSwitch.Core.Engine;

/// <summary>Fournit les flux de données vers l'ancien PC (réseau, ou mémoire pour une copie locale).</summary>
public interface ILaneSource
{
    /// <summary>Attend qu'un flux soit disponible.</summary>
    Stream Open(CancellationToken ct);

    /// <summary>Nombre de flux souhaités en parallèle.</summary>
    void SetTarget(int lanes);
}

public enum EngineOutcome
{
    /// <summary>Tous les fichiers ont atteint un état final.</summary>
    Completed,

    /// <summary>Pause ou fermeture demandée : la reprise est possible à tout moment.</summary>
    Stopped,

    /// <summary>Plus assez de place : arrêt propre, reprise possible après avoir fait de la place.</summary>
    DiskFull,

    /// <summary>Le disque de destination n'est plus accessible.</summary>
    DestinationLost,
}

public enum EnginePhase
{
    Idle,

    /// <summary>Contrôle de ce qui a été copié juste avant une coupure.</summary>
    Recovering,
    Copying,
    Finishing,
}

/// <summary>
/// Côté nouveau PC : réclame les fichiers manquants, les écrit, les vérifie et tient le journal.
/// <para>Un fichier passe toujours par : fichier « .partial » → relecture du disque et comparaison SHA-256
/// → journal → renommage sans écrasement → journal. Une coupure à n'importe quel endroit est récupérable.</para>
/// </summary>
public sealed partial class ReceiverEngine : IDisposable
{
    /// <summary>« 0 » si la dernière copie s'est arrêtée proprement, sinon le démarrage de Windows pendant lequel elle tournait.</summary>
    private const string OpenMark = "session_ouverte";
    private const string Closed = "0", DiskLost = "disque perdu";
    private const string SweepMark = "menage_a_faire";

    private readonly TransferJournal _journal;
    private readonly DestinationFileSystem _fs;
    private readonly TransferOptions _options;
    private readonly DestinationDirectories _directories;
    private readonly string[] _baseDirectories;
    private readonly BlockPool _pool;
    private readonly ProgressMeter _meter = new();
    private readonly string _tag;

    private readonly ConcurrentDictionary<long, PartialFile> _partials = new();

    /// <summary>Noms définitifs promis à un fichier en cours : deux fichiers ne peuvent pas viser le même.</summary>
    private readonly ConcurrentDictionary<string, long> _reserved = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _abortGate = new();

    // État d'une exécution (entre deux pauses).
    private WorkQueue _queue = null!;
    private CancellationTokenSource _stop = new();
    private ByteBoundedQueue<SmallJob> _smallJobs = null!;
    private BlockingCollection<CommitItem> _commits = null!;
    private SemaphoreSlim _finishingSlots = null!;
    private ConcurrentDictionary<Task, byte> _background = new();
    private EngineOutcome? _abort;
    private volatile int _targetLanes;
    private int _activeLanes;
    private int _running;

    public ReceiverEngine(TransferJournal journal, TransferOptions options, DestinationFileSystem? fileSystem = null)
    {
        _journal = journal;
        _options = options;
        _fs = fileSystem ?? new DestinationFileSystem();
        var destinations = journal.ReadDestinations();
        _baseDirectories = [.. destinations.Values.Distinct(StringComparer.OrdinalIgnoreCase)];
        _directories = new DestinationDirectories(destinations, _fs, journal);
        _pool = new BlockPool(options.BlockSize);
        _tag = journal.SessionTag;
        // Après un redémarrage, l'avancement affiché tient compte aussi des fichiers commencés.
        var totals = journal.ReadTotals();
        _meter.Reset(totals, totals.PartialBytes);
    }

    public EnginePhase Phase { get; private set; } = EnginePhase.Idle;

    /// <summary>Explication technique du dernier arrêt anormal (pour le journal interne).</summary>
    public string? AbortDetail { get; private set; }

    private int _checked, _toCheck;

    public TransferSnapshot Snapshot() => _meter.Snapshot(Volatile.Read(ref _activeLanes)) with { CheckedFiles = Volatile.Read(ref _checked), FilesToCheck = Volatile.Read(ref _toCheck) };

    private sealed record SmallJob(FileEntry Entry, byte[] Data, int Length, byte[] Sha256);

    private sealed class CommitItem
    {
        public required FileEntry Entry { get; init; }
        public string? PartialPath { get; init; }
        public string FinalPath { get; set; } = "";

        /// <summary>Gros fichier d'origine, pour rendre sa place et corriger le compteur d'octets partiels.</summary>
        public PartialFile? Partial { get; init; }
        public string? Failure { get; set; }
    }

    /// <summary>Le flux doit être rouvert, mais le problème du fichier concerné a déjà été traité.</summary>
    private sealed class LaneRestartException : Exception;

    /// <summary>
    /// Copie tout ce qui reste à copier. Bloquant. Peut être rappelé après une pause : la reprise est immédiate.
    /// </summary>
    public EngineOutcome Run(ILaneSource lanes, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("Le transfert est déjà en cours.");
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _stop = stop;
            _abort = null;
            AbortDetail = null;

            Phase = EnginePhase.Recovering;
            string windows = _options.ThisWindowsRun();
            string? before = _journal.GetMeta(OpenMark);
            bool interrupted = before is not (null or Closed);
            if (interrupted) _journal.SetMeta(SweepMark, "1");
            else _journal.SetMeta(OpenMark, windows);
            try
            {
                Recover(interrupted && !WindowsRun.IsSame(before, windows), stop.Token);
                // Pas avant : une vérification interrompue doit être refaite en entier.
                if (interrupted) _journal.SetMeta(OpenMark, windows);
            }
            catch (OperationCanceledException)
            {
                return EngineOutcome.Stopped;
            }

            Phase = EnginePhase.Copying;
            var outcome = Copy(lanes, stop);
            if (outcome == EngineOutcome.Completed)
            {
                Phase = EnginePhase.Finishing;
                FinishDirectories();
                SweepLeftovers();
            }
            // Disque débranché d'un coup : ce qu'il contient vraiment sera à vérifier.
            TryCloseJournal(outcome == EngineOutcome.DestinationLost ? DiskLost : Closed);
            return outcome;
        }
        finally
        {
            Phase = EnginePhase.Idle;
            Volatile.Write(ref _running, 0);
        }
    }

    private EngineOutcome Copy(ILaneSource lanes, CancellationTokenSource stop)
    {
        var started = _journal.ReadInState(FileState.InProgress)
            .Select(e => _partials.TryGetValue(e.Id, out var partial) ? partial.Entry : e).ToList();
        var totals = _journal.ReadTotals();
        _meter.Reset(totals, started.Sum(e => _partials.TryGetValue(e.Id, out var p) ? p.Written : e.Validated));
        _queue = new WorkQueue(_journal, totals.Files - totals.FinishedFiles, started);
        _smallJobs = new ByteBoundedQueue<SmallJob>(_options.SmallQueueBytes);
        _commits = new BlockingCollection<CommitItem>(new ConcurrentQueue<CommitItem>(), 20_000);
        _finishingSlots = new SemaphoreSlim(8);
        _background = new ConcurrentDictionary<Task, byte>();
        _targetLanes = _options.MinLanes;
        lanes.SetTarget(_targetLanes);

        using var wake = stop.Token.Register(_queue.Wake);
        var committer = StartThread(CommitLoop, "PC Switch - finalisation");
        var writers = Enumerable.Range(0, _options.SmallWriters).Select(i => StartThread(SmallWriterLoop, $"PC Switch - écriture {i}")).ToList();
        var laneThreads = Enumerable.Range(0, _options.MaxLanes).Select(i => StartThread(() => LaneLoop(i, lanes, stop.Token), $"PC Switch - flux {i}")).ToList();
        using (var supervisorStop = new ManualResetEventSlim())
        {
            var supervisor = StartThread(() => Supervise(lanes, supervisorStop), "PC Switch - mesure");
            while (!_queue.AllDone && !stop.IsCancellationRequested) _queue.WaitUntilDone(500);

            // Ordre d'arrêt : on ne reçoit plus, on écrit ce qui est reçu, on finalise ce qui est écrit.
            _queue.Wake();
            laneThreads.ForEach(t => t.Join());
            _smallJobs.Close();
            writers.ForEach(t => t.Join());
            WaitForBackgroundWork();
            foreach (var partial in _partials.Values) partial.WaitForVerification();
            WaitForBackgroundWork();
            _commits.CompleteAdding();
            committer.Join();
            supervisorStop.Set();
            supervisor.Join();
        }
        SuspendPartials();
        _reserved.Clear();
        _commits.Dispose();
        _finishingSlots.Dispose();
        return _abort ?? (_queue.AllDone ? EngineOutcome.Completed : EngineOutcome.Stopped);
    }

    private static Thread StartThread(ThreadStart work, string name)
    {
        var thread = new Thread(work) { IsBackground = true, Name = name };
        thread.Start();
        return thread;
    }

    private void RunInBackground(Action work)
    {
        var task = new Task(work);
        _background[task] = 0;
        task.ContinueWith(t => _background.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        task.Start(TaskScheduler.Default);
    }

    private void WaitForBackgroundWork()
    {
        foreach (var task in _background.Keys)
        {
            try
            {
                task.Wait();
            }
            catch (AggregateException e)
            {
                Log.Write("Tâche d'arrière-plan", e.GetBaseException());
            }
        }
    }

    /// <summary>Arrêt anormal mais propre : rien d'incomplet ne porte un nom définitif et le journal permet de reprendre.</summary>
    private void Abort(EngineOutcome outcome, Exception cause)
    {
        lock (_abortGate)
        {
            if (_abort is not null || _stop.IsCancellationRequested) return;
            _abort = outcome;
            AbortDetail = cause.Message;
        }
        Log.Write("Arrêt du transfert (" + outcome + ")", cause);
        _stop.Cancel();
    }

    /// <summary>Vérifie une fois par seconde la place libre et mesure le débit ; ajuste le nombre de flux.</summary>
    private void Supervise(ILaneSource lanes, ManualResetEventSlim stop)
    {
        const int secondsPerMeasure = 5;
        var tuner = new LaneTuner(_options.MinLanes, _options.MaxLanes);
        double lastWork = _meter.Work;
        long lastTime = Environment.TickCount64;
        int seconds = 0;
        while (!stop.Wait(1000))
        {
            _meter.Sample();
            CheckFreeSpace();
            if (++seconds % secondsPerMeasure != 0) continue;
            double work = _meter.Work;
            long now = Environment.TickCount64;
            int target = tuner.Sample((work - lastWork) * 1000 / Math.Max(1, now - lastTime));
            lastWork = work;
            lastTime = now;
            if (target == _targetLanes) continue;
            _targetLanes = target;
            lanes.SetTarget(target);
            _queue.Wake();
        }
    }

    private void CheckFreeSpace()
    {
        if (_options.FreeSpaceFloor <= 0) return;
        foreach (string directory in _baseDirectories)
        {
            try
            {
                if (_fs.GetFreeBytes(directory) < _options.FreeSpaceFloor)
                    Abort(EngineOutcome.DiskFull, new WindowsIoException(IoErrors.DiskFull, "Espace libre insuffisant", directory));
            }
            catch (IOException e)
            {
                if (IoErrors.IsVolumeLost(IoErrors.CodeOf(e)) || IoErrors.CodeOf(e) == IoErrors.PathNotFound) Abort(EngineOutcome.DestinationLost, e);
            }
        }
    }

    // ---- Reprise après une coupure ----

    private void Recover(bool filesMayBeDamaged, CancellationToken ct)
    {
        // Fichiers vérifiés dont le renommage n'a peut-être pas eu lieu.
        foreach (var entry in _journal.ReadInState(FileState.Verified))
        {
            ct.ThrowIfCancellationRequested();
            FinishRename(entry, ct);
        }

        if (!filesMayBeDamaged) return;
        // Coupure de courant : Windows a pu ne pas avoir écrit les derniers petits fichiers. On les relit tous.
        long since = _journal.LastFinishedTicks - _options.RecheckWindow.Ticks;
        var (recent, recentLarge) = _journal.ReadCopiedSince(since);
        int damaged = 0;
        Volatile.Write(ref _checked, 0);
        Volatile.Write(ref _toCheck, recent.Count);
        Parallel.ForEach(recent, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, entry =>
        {
            string final = _directories.FullPath(entry.RootId, entry.Destination!);
            bool intact = FileMatches(final, entry.Size, entry.Sha256!, ct);
            Interlocked.Increment(ref _checked);
            if (intact) return;
            TakeBackDamagedCopy(entry, final);
            _journal.SaveReset(entry);
            Interlocked.Increment(ref damaged);
        });
        // Les gros fichiers étaient forcés sur le disque avant d'être renommés : seul le renommage a pu se perdre.
        foreach (var entry in recentLarge)
        {
            ct.ThrowIfCancellationRequested();
            var info = _fs.Probe(_directories.FullPath(entry.RootId, entry.Destination!));
            if (info.IsPlainFile && info.Size == entry.Size) continue;
            damaged++;
            FinishRename(entry, ct);
        }
        Log.Write($"Reprise après interruption : {recent.Count + recentLarge.Count} fichiers récents revérifiés, {damaged} à reprendre.");
    }

    /// <summary>Termine le renommage d'un fichier déjà vérifié ; à défaut, le fichier sera recopié.</summary>
    private void FinishRename(FileEntry entry, CancellationToken ct)
    {
        string final = _directories.FullPath(entry.RootId, entry.Destination!);
        string partial = PartialPathFor(entry, final);
        if (_fs.Probe(partial).IsPlainFile && FileMatches(partial, entry.Size, entry.Sha256!, ct))
        {
            var item = new CommitItem { Entry = entry, PartialPath = partial, FinalPath = final };
            GiveFinalName(item);
            if (item.Failure is null)
            {
                _journal.SaveFinished([entry]);
                return;
            }
        }
        else if (FileMatches(final, entry.Size, entry.Sha256!, ct))
        {
            entry.State = FileState.Copied;
            _journal.SaveFinished([entry]);
            return;
        }
        TryDeletePartial(partial);
        _journal.SaveReset(entry);
    }

    /// <summary>
    /// Copie abîmée par une coupure de courant : même taille et exactement la même date que celles posées par PC Switch,
    /// mais contenu différent. Elle redevient un fichier partiel et sera refaite. Au moindre doute (l'utilisateur a pu
    /// modifier le fichier), on n'y touche pas : l'original sera recopié à côté.
    /// </summary>
    private void TakeBackDamagedCopy(FileEntry entry, string final)
    {
        var info = _fs.Probe(final);
        if (!info.IsPlainFile || info.Size != entry.Size || info.LastWriteTime != entry.LastWriteTime) return;
        string partial = PartialPathFor(entry, final);
        TryDeletePartial(partial);
        int error = _fs.Rename(final, partial, takeBack: true);
        if (error != 0) Log.Write($"Copie abîmée non reprise (code {error}) : {LongPath.Strip(final)}");
    }

    private bool FileMatches(string path, long size, byte[] sha256, CancellationToken ct)
    {
        var info = _fs.Probe(path);
        // Un fichier « en ligne uniquement » n'est jamais lu : cela le ferait télécharger.
        if (!info.IsPlainFile || info.Size != size || FileAttributesEx.IsOnlineOnly(info.Attributes)) return false;
        using var handle = SourceFile.OpenShared(path, out _);
        if (handle is null) return false;
        byte[] buffer = _pool.Rent();
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long position = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = _fs.Read(handle, buffer, position);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
                position += read;
            }
            return position == size && CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), sha256);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            _pool.Return(buffer);
        }
    }

    // ---- Choix de l'emplacement ----

    private string PartialPathFor(FileEntry entry, string finalPath) =>
        LongPath.Combine(Path.GetDirectoryName(finalPath)!, PartialNames.For(_tag, entry.Id));

    /// <summary>
    /// Trouve où ranger un fichier. Si le nom est pris : à l'identique → rien à faire ; différent → « (ancien PC) ».
    /// </summary>
    /// <param name="sha256">Empreinte de l'original, ou null si les fichiers de même taille ont déjà été comparés.</param>
    /// <returns>Vrai si un fichier identique est déjà présent.</returns>
    private bool ChooseDestination(FileEntry entry, byte[]? sha256, out string finalPath, CancellationToken ct)
    {
        if (!PathGuard.TryValidate(entry.Path, out string safe, out string problem)) throw new UnsafePathException(entry.Path + " (" + problem + ")");
        string directory = _directories.Ensure(entry.RootId, LongPath.DirectoryOf(safe));
        string name = LongPath.NameOf(safe);
        for (int attempt = 0; attempt < 100_000; attempt++)
        {
            string candidate = ConflictNamer.ForFile(name, attempt);
            string relative = directory.Length == 0 ? candidate : directory + "\\" + candidate;
            string full = PathGuard.CombineInside(_directories.BaseOf(entry.RootId), relative);
            var info = _fs.Probe(full);
            if (info.Error is not (0 or IoErrors.FileNotFound or IoErrors.PathNotFound or IoErrors.AccessDenied or IoErrors.SharingViolation))
                throw new WindowsIoException(info.Error, "Accès à l'emplacement", full);
            if (info.Exists)
            {
                if (sha256 is null || !FileMatches(full, entry.Size, sha256, ct)) continue;
                entry.Destination = relative;
                finalPath = full;
                return true;
            }
            if (_reserved.GetOrAdd(full, entry.Id) != entry.Id) continue;
            entry.Destination = relative;
            finalPath = full;
            return false;
        }
        throw new IOException("Trop de fichiers portent déjà ce nom.");
    }

    /// <summary>Un fichier de même taille existe-t-il déjà sous ce nom (ou sous un nom « ancien PC ») ?</summary>
    private bool SameSizeAlreadyThere(FileEntry entry, string safe)
    {
        string directory = _directories.FullPath(entry.RootId, _directories.Ensure(entry.RootId, LongPath.DirectoryOf(safe)));
        string name = LongPath.NameOf(safe);
        for (int attempt = 0; attempt < 1000; attempt++)
        {
            var info = _fs.Probe(LongPath.Combine(directory, ConflictNamer.ForFile(name, attempt)));
            if (!info.Exists) return false;
            if (info.IsPlainFile && info.Size == entry.Size) return true;
        }
        return false;
    }

    private void ReleaseName(FileEntry entry)
    {
        if (entry.Destination is null) return;
        string full = _directories.FullPath(entry.RootId, entry.Destination);
        _reserved.TryRemove(new KeyValuePair<string, long>(full, entry.Id));
    }

    // ---- Petits fichiers ----

    private void SmallWriterLoop()
    {
        while (_smallJobs.Take() is { } job)
        {
            try
            {
                // Après un arrêt (pause, fermeture, disque plein…), ne plus rien écrire : ces fichiers seront redemandés.
                // Une pause est ainsi immédiate, même avec des milliers de petits fichiers en attente.
                if (_abort is null && !_stop.IsCancellationRequested) WriteSmall(job);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                WriteTrouble(job.Entry, e);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(job.Data);
                _smallJobs.Release(job.Length);
            }
        }
    }

    private void WriteSmall(SmallJob job)
    {
        var entry = job.Entry;
        entry.Sha256 = job.Sha256;
        if (ChooseDestination(entry, job.Sha256, out string final, _stop.Token))
        {
            entry.State = FileState.Identical;
            _commits.Add(new CommitItem { Entry = entry });
            return;
        }

        string partial = PartialPathFor(entry, final);
        bool matches;
        try
        {
            using var handle = _fs.CreatePartial(partial);
            _fs.Write(handle, job.Data.AsSpan(0, job.Length), 0);
            matches = ReadBackMatches(handle, job.Length, job.Sha256);
            if (matches) _fs.SetMetadata(handle, entry.CreationTime, entry.LastWriteTime, entry.Attributes);
        }
        catch
        {
            TryDeletePartial(partial);
            throw;
        }
        if (!matches)
        {
            TryDeletePartial(partial);
            RetryOrFail(entry, Reason.HashMismatch, null);
            return;
        }
        entry.Validated = job.Length;
        _commits.Add(new CommitItem { Entry = entry, PartialPath = partial, FinalPath = final });
    }

    private bool ReadBackMatches(SafeFileHandle handle, int length, byte[] expected)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(length, 1));
        try
        {
            int total = 0;
            while (total < length)
            {
                int read = _fs.Read(handle, buffer.AsSpan(total, length - total), total);
                if (read == 0) return false;
                total += read;
            }
            Span<byte> actual = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(buffer.AsSpan(0, length), actual);
            return actual.SequenceEqual(expected);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ---- Gros fichiers ----

    /// <summary>Résultat de la relecture d'un gros fichier.</summary>
    private void LargeVerified(PartialFile partial, bool matches, Exception? failure)
    {
        var entry = partial.Entry;
        if (failure is not null || !matches) ReleaseSlot(partial);
        if (failure is not null)
        {
            WriteTrouble(entry, failure);
            return;
        }
        if (matches)
        {
            _partials.TryRemove(entry.Id, out _);
            partial.Dispose();
            _commits.Add(new CommitItem { Entry = entry, PartialPath = partial.PartialPath, FinalPath = partial.FinalPath, Partial = partial });
            return;
        }
        DropPartial(entry);
        RetryOrFail(entry, Reason.HashMismatch, null);
    }

    private void ReleaseSlot(PartialFile partial)
    {
        if (!partial.HoldsSlot) return;
        partial.HoldsSlot = false;
        _finishingSlots.Release();
    }

    /// <summary>Abandonne ce qui a été reçu d'un gros fichier (il a changé, ou sa destination pose problème).</summary>
    private void DropPartial(FileEntry entry)
    {
        if (!_partials.TryRemove(entry.Id, out var partial)) return;
        ReleaseSlot(partial);
        _meter.Partial(-partial.Written);
        partial.Abandon();
        TryDeletePartial(partial.PartialPath);
        ReleaseName(entry);
    }

    private void SuspendPartials()
    {
        foreach (var partial in _partials.Values)
        {
            ReleaseSlot(partial);
            try
            {
                partial.Suspend();
            }
            catch (Exception e)
            {
                // Le dernier point de reprise enregistré reste valable.
                Log.Write("Point de reprise", e);
            }
        }
    }

    private void TryDeletePartial(string path)
    {
        try
        {
            _fs.DeletePartial(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _journal.SetMeta(SweepMark, "1");
            Log.Write("Fichier partiel à nettoyer plus tard", e);
        }
    }

    // ---- Finalisation ----

    private void CommitLoop()
    {
        const int maxBatch = 500;
        var batch = new List<CommitItem>(maxBatch);
        foreach (var first in _commits.GetConsumingEnumerable())
        {
            batch.Clear();
            batch.Add(first);
            while (batch.Count < maxBatch && _commits.TryTake(out var next)) batch.Add(next);
            try
            {
                CommitBatch(batch);
            }
            catch (Exception e)
            {
                // Le journal ne peut plus écrire (disque système plein, par exemple).
                Abort(IoErrors.IsDiskFull(e) || Database.IsFull(e) ? EngineOutcome.DiskFull : EngineOutcome.DestinationLost, e);
            }
        }
    }

    private void CommitBatch(List<CommitItem> batch)
    {
        var toRename = batch.Where(i => i.PartialPath is not null).ToList();
        if (toRename.Count > 0)
        {
            // 1. Le journal sait que l'empreinte est bonne et quel nom sera donné…
            _journal.SaveVerified([.. toRename.Select(i => i.Entry)]);
            // 2. …le nom définitif est donné…
            if (toRename.Count < 8) toRename.ForEach(GiveFinalName);
            else Parallel.ForEach(toRename, new ParallelOptions { MaxDegreeOfParallelism = _options.SmallWriters }, GiveFinalName);
        }
        // 3. …et le journal note que c'est fini.
        _journal.SaveFinished([.. batch.Where(i => i.Failure is null).Select(i => i.Entry)]);

        foreach (var item in batch)
        {
            var entry = item.Entry;
            if (item.Partial is { } partial)
            {
                _meter.Partial(-partial.Written);
                ReleaseSlot(partial);
            }
            if (item.Failure is not null)
            {
                RetryOrFail(entry, Reason.WriteError, item.Failure);
                continue;
            }
            ReleaseName(entry);
            _meter.Finished(entry.State, entry.Size);
            _queue.Completed();
        }
    }

    /// <summary>Renomme le fichier vérifié, sans jamais écraser. Si le nom vient d'être pris, en choisit un autre.</summary>
    private void GiveFinalName(CommitItem item)
    {
        var entry = item.Entry;
        int blocked = 0;
        while (true)
        {
            int error = _fs.Rename(item.PartialPath!, item.FinalPath);
            if (error == 0)
            {
                entry.State = FileState.Copied;
                return;
            }
            if (_fs.Probe(item.FinalPath).Exists)
            {
                ReleaseName(entry);
                if (ChooseDestination(entry, entry.Sha256, out string other, CancellationToken.None))
                {
                    TryDeletePartial(item.PartialPath!);
                    entry.State = FileState.Identical;
                    return;
                }
                item.FinalPath = other;
                continue;
            }
            // Un antivirus inspecte souvent un fichier qui vient d'être créé : patienter un peu suffit.
            if (error is IoErrors.SharingViolation or IoErrors.LockViolation or IoErrors.AccessDenied && ++blocked <= 8)
            {
                Thread.Sleep(40 * blocked);
                continue;
            }
            item.Failure = new WindowsIoException(error, "Renommage").Message;
            TryDeletePartial(item.PartialPath!);
            return;
        }
    }

    // ---- Problèmes ----

    /// <summary>L'ancien PC n'a pas pu fournir le fichier.</summary>
    private void SourceTrouble(FileEntry entry, Reason reason, int code)
    {
        if (reason is Reason.Locked or Reason.ReadError or Reason.KeepsChanging) RetryOrFail(entry, reason, Explain(code));
        else SourceFailure(entry, reason, code);
    }

    private void SourceFailure(FileEntry entry, Reason reason, int code) => Fail(entry, reason, Explain(code));

    private static string? Explain(int code) => code == 0 ? null : new WindowsIoException(code, "Lecture").Message;

    /// <summary>Une écriture a échoué : problème général (disque plein, disque débranché) ou limité à ce fichier ?</summary>
    private void WriteTrouble(FileEntry entry, Exception error)
    {
        if (IoErrors.IsDiskFull(error) || Database.IsFull(error))
        {
            Abort(EngineOutcome.DiskFull, error);
            return;
        }
        int code = IoErrors.CodeOf(error);
        string root = Path.GetPathRoot(LongPath.Normalize(_directories.BaseOf(entry.RootId))) ?? "";
        if (IoErrors.IsVolumeLost(code) || !Directory.Exists(root))
        {
            Abort(EngineOutcome.DestinationLost, error);
            return;
        }
        if (_stop.IsCancellationRequested) return;
        DropPartial(entry);
        if (error is UnsafePathException) Fail(entry, Reason.UnsafePath, error.Message);
        else RetryOrFail(entry, Reason.WriteError, error.Message);
    }

    private void RetryOrFail(FileEntry entry, Reason reason, string? detail)
    {
        entry.Attempts++;
        ReleaseName(entry);
        if (entry.Attempts >= _options.MaxAttempts)
        {
            Fail(entry, reason, detail);
            return;
        }
        entry.State = FileState.Pending;
        entry.Validated = 0;
        entry.Destination = null;
        entry.Sha256 = null;
        _journal.SaveReset(entry);
        _queue.Delay(entry, _options.RetryDelay * entry.Attempts);
    }

    private void Fail(FileEntry entry, Reason reason, string? detail)
    {
        ReleaseName(entry);
        _journal.SaveFailed(entry, reason, detail);
        _meter.Finished(Reasons.IsError(reason) ? FileState.Failed : FileState.NotCopied, entry.Size);
        _queue.Completed();
    }

    // ---- Fin du transfert ----

    /// <summary>Crée les dossiers vides, puis rend aux dossiers créés leurs dates d'origine.</summary>
    private void FinishDirectories()
    {
        foreach (var (directory, _) in _journal.ReadDirectoriesDeepestFirst())
        {
            try
            {
                if (!PathGuard.TryValidate(directory.Path, out string safe, out string problem)) throw new UnsafePathException(directory.Path + " (" + problem + ")");
                _directories.Ensure(directory.RootId, safe);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or UnsafePathException)
            {
                Log.Write("Dossier " + directory.Path, e);
                _journal.AddSkipped([new SkippedItem(_journal.LastSkippedId + 1, directory.RootId, directory.Path, true, 0,
                    e is UnsafePathException ? Reason.UnsafePath : Reason.WriteError)]);
            }
        }
        RestoreDirectoryDates();
    }

    /// <summary>Rend leurs dates d'origine aux dossiers créés par ce transfert. Ceux qui existaient déjà ne sont pas touchés.</summary>
    private void RestoreDirectoryDates()
    {
        foreach (var (directory, created) in _journal.ReadDirectoriesDeepestFirst())
        {
            if (!created) continue;
            try
            {
                if (PathGuard.TryValidate(directory.Path, out string safe, out _) && _directories.Find(directory.RootId, safe) is { } actual)
                    _fs.SetDirectoryMetadata(_directories.FullPath(directory.RootId, actual), directory.CreationTime, directory.LastWriteTime, directory.Attributes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write("Dates du dossier " + directory.Path, e);
            }
        }
    }

    /// <summary>
    /// Transfert abandonné pour de bon : retire les fichiers commencés et pas finis. Les fichiers déjà copiés et vérifiés restent.
    /// </summary>
    public void DiscardUnfinished()
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("Le transfert est en cours.");
        try
        {
            foreach (var partial in _partials.Values) partial.Dispose();
            _partials.Clear();
            _journal.SetMeta(SweepMark, "1");
            SweepLeftovers();
            RestoreDirectoryDates();
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>Après une interruption, retire les fichiers partiels orphelins de cette session (reconnus à leur étiquette).</summary>
    private void SweepLeftovers()
    {
        if (_journal.GetMeta(SweepMark) != "1") return;
        var folders = new HashSet<string>(_baseDirectories, StringComparer.OrdinalIgnoreCase);
        foreach (var (directory, _) in _journal.ReadDirectoriesDeepestFirst())
        {
            if (PathGuard.TryValidate(directory.Path, out string safe, out _) && _directories.Find(directory.RootId, safe) is { } actual)
                folders.Add(_directories.FullPath(directory.RootId, actual));
        }
        var items = new List<DirectoryItem>();
        foreach (string folder in folders)
        {
            if (DirectoryLister.List(folder, items) != 0) continue;
            foreach (var item in items)
                if (!item.IsDirectory && PartialNames.BelongsTo(item.Name, _tag)) TryDeletePartial(LongPath.Combine(folder, item.Name));
        }
        _journal.SetMeta(SweepMark, "0");
    }

    private void TryCloseJournal(string mark)
    {
        try
        {
            _journal.SetMeta(OpenMark, mark);
            _journal.Checkpoint();
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            // Sans cette marque, la prochaine reprise fera simplement plus de vérifications.
            Log.Write("Fermeture du journal", e);
        }
    }

    public void Dispose()
    {
        foreach (var partial in _partials.Values) partial.Dispose();
        _partials.Clear();
    }
}
