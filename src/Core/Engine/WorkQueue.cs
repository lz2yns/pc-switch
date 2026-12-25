using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Engine;

/// <summary>
/// Fichiers restant à copier. La liste est lue dans le journal par pages : la mémoire utilisée ne dépend pas
/// du nombre de fichiers.
/// </summary>
internal sealed class WorkQueue
{
    private const int PageSize = 2000;

    private sealed class Cursor(WorkTurn turn)
    {
        public readonly WorkTurn Turn = turn;
        public readonly Queue<FileEntry> Page = new();
        public long LastId;
        public bool Exhausted;
    }

    private readonly TransferJournal _journal;
    private readonly object _gate = new();
    private readonly Cursor _small = new(WorkTurn.Small), _large = new(WorkTurn.Large), _last = new(WorkTurn.Last);
    private readonly Queue<FileEntry> _returned = new();
    private readonly PriorityQueue<FileEntry, long> _delayed = new();
    private readonly long _lastCount;
    private long _remaining;

    public WorkQueue(TransferJournal journal, long remaining, IEnumerable<FileEntry> alreadyStarted)
    {
        _journal = journal;
        _remaining = remaining;
        _lastCount = journal.CountLast();
        foreach (var entry in alreadyStarted) _returned.Enqueue(entry);
    }

    public bool AllDone => Interlocked.Read(ref _remaining) <= 0;

    /// <summary>
    /// Prochain fichier à demander. Un flux s'occupe d'abord des gros fichiers, les autres d'abord des petits.
    /// Ceux qui doivent passer en dernier attendent que tous les autres aient atteint leur état final.
    /// </summary>
    public FileEntry? TryTake(bool preferLarge)
    {
        lock (_gate)
        {
            if (_returned.TryDequeue(out var returned)) return returned;
            if (_delayed.TryPeek(out _, out long due) && due <= Environment.TickCount64) return _delayed.Dequeue();
            var next = preferLarge ? Next(_large) ?? Next(_small) : Next(_small) ?? Next(_large);
            return next ?? (Interlocked.Read(ref _remaining) <= _lastCount ? Next(_last) : null);
        }
    }

    private FileEntry? Next(Cursor cursor)
    {
        if (cursor.Page.Count == 0 && !cursor.Exhausted)
        {
            var page = _journal.ReadWork(cursor.Turn, cursor.LastId, PageSize);
            foreach (var entry in page) cursor.Page.Enqueue(entry);
            if (page.Count > 0) cursor.LastId = page[^1].Id;
            if (page.Count < PageSize) cursor.Exhausted = true;
        }
        return cursor.Page.TryDequeue(out var next) ? next : null;
    }

    /// <summary>Rend un fichier demandé mais non reçu (flux coupé) : il repassera en priorité.</summary>
    public void Return(FileEntry entry)
    {
        lock (_gate)
        {
            _returned.Enqueue(entry);
            Monitor.PulseAll(_gate);
        }
    }

    public void Delay(FileEntry entry, TimeSpan delay)
    {
        lock (_gate)
        {
            _delayed.Enqueue(entry, Environment.TickCount64 + (long)delay.TotalMilliseconds);
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Un fichier a atteint son état final (copié, ignoré ou en erreur).</summary>
    public void Completed()
    {
        long remaining = Interlocked.Decrement(ref _remaining);
        if (remaining > 0 && remaining != _lastCount) return;
        lock (_gate) Monitor.PulseAll(_gate);
    }

    /// <summary>Attend qu'il se passe quelque chose, au plus <paramref name="milliseconds"/>.</summary>
    public void WaitForChange(int milliseconds)
    {
        lock (_gate)
        {
            if (AllDone || _returned.Count > 0) return;
            if (_delayed.TryPeek(out _, out long due)) milliseconds = (int)Math.Clamp(due - Environment.TickCount64, 1, milliseconds);
            Monitor.Wait(_gate, milliseconds);
        }
    }

    /// <summary>Attend que tout soit terminé, au plus <paramref name="milliseconds"/>.</summary>
    public void WaitUntilDone(int milliseconds)
    {
        lock (_gate)
            if (!AllDone) Monitor.Wait(_gate, milliseconds);
    }

    public void Wake()
    {
        lock (_gate) Monitor.PulseAll(_gate);
    }
}
