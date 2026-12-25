using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Engine;

/// <summary>État du transfert à un instant donné, tel qu'affiché à l'utilisateur.</summary>
public sealed record TransferSnapshot
{
    public long Files { get; init; }
    public long Bytes { get; init; }
    public long DoneFiles { get; init; }
    public long DoneBytes { get; init; }
    public long CopiedFiles { get; init; }
    public long CopiedBytes { get; init; }
    public long IdenticalFiles { get; init; }
    public long FailedFiles { get; init; }
    public long NotCopiedFiles { get; init; }

    /// <summary>Fichiers écartés dès l'analyse car ils n'existent qu'en ligne.</summary>
    public long OnlineOnlyFiles { get; init; }

    /// <summary>Éléments que l'ancien PC n'a pas pu ouvrir dès l'analyse.</summary>
    public long UnreadableItems { get; init; }

    public double BytesPerSecond { get; init; }
    public double? SecondsLeft { get; init; }
    public string? CurrentFile { get; init; }
    public int Lanes { get; init; }

    /// <summary>Après une coupure de courant : fichiers récents déjà relus, et leur nombre total.</summary>
    public int CheckedFiles { get; init; }
    public int FilesToCheck { get; init; }

    /// <summary>Part accomplie, de 0 à 1 (0 tant que la liste n'est pas connue).</summary>
    public double Fraction => Bytes > 0 ? Math.Clamp((double)DoneBytes / Bytes, 0, 1) : Files > 0 ? Math.Clamp((double)DoneFiles / Files, 0, 1) : 0;
}

public static class ProgressEstimate
{
    /// <summary>
    /// Un petit fichier coûte plus cher que ses octets : chaque fichier compte donc aussi pour ce forfait,
    /// sans quoi les durées annoncées seraient trop optimistes.
    /// </summary>
    public const long FileOverhead = 192 * 1024;
}

/// <summary>Compte ce qui est fait et en déduit vitesse et temps restant.</summary>
internal sealed class ProgressMeter
{
    private const long FileOverhead = ProgressEstimate.FileOverhead;

    private const int SpeedWindowMs = 8_000;
    private const int EstimateWindowMs = 45_000;

    private readonly Lock _gate = new();
    private readonly Queue<(long Time, long Received, double Work)> _samples = new();
    private JournalTotals _start = new();
    private long _copiedFiles, _copiedBytes, _identicalFiles, _identicalBytes, _failedFiles, _failedBytes, _notCopiedFiles, _notCopiedBytes;
    private long _partialBytes, _received, _sizeChange;
    private double? _secondsLeft;
    private volatile string? _currentFile;

    public string? CurrentFile { set => _currentFile = value; }

    public void Reset(JournalTotals totals, long partialBytes)
    {
        lock (_gate)
        {
            _start = totals;
            _copiedFiles = _copiedBytes = _identicalFiles = _identicalBytes = _failedFiles = _failedBytes = _notCopiedFiles = _notCopiedBytes = 0;
            _partialBytes = partialBytes;
            _sizeChange = 0;
            _samples.Clear();
            _secondsLeft = null;
        }
    }

    public void Received(long bytes) => Interlocked.Add(ref _received, bytes);

    /// <summary>Octets écrits d'un gros fichier pas encore terminé (négatif quand on le recommence).</summary>
    public void Partial(long bytes) => Interlocked.Add(ref _partialBytes, bytes);

    /// <summary>La taille réelle d'un fichier diffère de celle vue à l'analyse.</summary>
    public void SizeChanged(long difference) => Interlocked.Add(ref _sizeChange, difference);

    public void Finished(FileState state, long size)
    {
        ref long files = ref _failedFiles;
        ref long bytes = ref _failedBytes;
        switch (state)
        {
            case FileState.Copied: files = ref _copiedFiles; bytes = ref _copiedBytes; break;
            case FileState.Identical: files = ref _identicalFiles; bytes = ref _identicalBytes; break;
            case FileState.NotCopied: files = ref _notCopiedFiles; bytes = ref _notCopiedBytes; break;
        }
        Interlocked.Increment(ref files);
        Interlocked.Add(ref bytes, size);
    }

    /// <summary>Travail accompli depuis le début (octets + forfait par fichier).</summary>
    public double Work => Interlocked.Read(ref _received) + (Interlocked.Read(ref _copiedFiles) + Interlocked.Read(ref _identicalFiles)) * (double)FileOverhead;

    /// <summary>À appeler environ une fois par seconde.</summary>
    public void Sample()
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            _samples.Enqueue((now, Interlocked.Read(ref _received), Work));
            while (_samples.Count > 2 && now - _samples.Peek().Time > EstimateWindowMs) _samples.Dequeue();

            var first = _samples.Peek();
            double elapsed = (now - first.Time) / 1000.0;
            double rate = elapsed > 0 ? (Work - first.Work) / elapsed : 0;
            if (elapsed < 3 || rate < 1)
            {
                if (elapsed >= 20) _secondsLeft = null;
                return;
            }
            var (files, bytes, doneFiles, doneBytes) = Counts();
            double left = Math.Max(0, bytes - doneBytes) + Math.Max(0, files - doneFiles) * (double)FileOverhead;
            double estimate = left / rate;
            // Lissage : l'affichage ne doit pas sauter d'une minute à l'autre.
            _secondsLeft = _secondsLeft is null ? estimate : _secondsLeft * 0.85 + estimate * 0.15;
        }
    }

    private double Speed()
    {
        if (_samples.Count < 2) return 0;
        var last = _samples.Last();
        var first = _samples.First(s => last.Time - s.Time <= SpeedWindowMs);
        return last.Time > first.Time ? (last.Received - first.Received) * 1000.0 / (last.Time - first.Time) : 0;
    }

    private (long Files, long Bytes, long DoneFiles, long DoneBytes) Counts()
    {
        long doneFiles = _start.FinishedFiles + Interlocked.Read(ref _copiedFiles) + Interlocked.Read(ref _identicalFiles)
                         + Interlocked.Read(ref _failedFiles) + Interlocked.Read(ref _notCopiedFiles);
        long doneBytes = _start.FinishedBytes + Interlocked.Read(ref _copiedBytes) + Interlocked.Read(ref _identicalBytes)
                         + Interlocked.Read(ref _failedBytes) + Interlocked.Read(ref _notCopiedBytes) + Interlocked.Read(ref _partialBytes);
        long bytes = _start.Bytes + Interlocked.Read(ref _sizeChange);
        return (_start.Files, bytes, doneFiles, Math.Min(doneBytes, bytes));
    }

    public TransferSnapshot Snapshot(int lanes)
    {
        lock (_gate)
        {
            var (files, bytes, doneFiles, doneBytes) = Counts();
            return new TransferSnapshot
            {
                Files = files,
                Bytes = bytes,
                DoneFiles = doneFiles,
                DoneBytes = doneBytes,
                CopiedFiles = _start.CopiedFiles + Interlocked.Read(ref _copiedFiles),
                CopiedBytes = _start.CopiedBytes + Interlocked.Read(ref _copiedBytes),
                IdenticalFiles = _start.IdenticalFiles + Interlocked.Read(ref _identicalFiles),
                FailedFiles = _start.FailedFiles + Interlocked.Read(ref _failedFiles),
                NotCopiedFiles = _start.NotCopiedFiles + Interlocked.Read(ref _notCopiedFiles),
                BytesPerSecond = Speed(),
                SecondsLeft = doneFiles >= files ? 0 : _secondsLeft,
                CurrentFile = _currentFile,
                Lanes = lanes,
            };
        }
    }
}
