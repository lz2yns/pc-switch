namespace PcSwitch.Core.Engine;

/// <summary>File d'attente dont la taille est bornée en octets : c'est elle qui empêche la mémoire de gonfler.</summary>
internal sealed class ByteBoundedQueue<T>(long maxBytes) where T : class
{
    private readonly Queue<(T Item, long Bytes)> _items = new();
    private readonly object _gate = new();
    private long _bytes;
    private bool _closed;

    /// <summary>Ajoute un élément, en attendant qu'il y ait de la place.</summary>
    public void Add(T item, long bytes, CancellationToken ct)
    {
        lock (_gate)
        {
            while (_bytes > 0 && _bytes + bytes > maxBytes)
            {
                ct.ThrowIfCancellationRequested();
                Monitor.Wait(_gate, 200);
            }
            if (_closed) throw new OperationCanceledException();
            _items.Enqueue((item, bytes));
            _bytes += bytes;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Prend le prochain élément ; null quand la file est fermée et vide.</summary>
    public T? Take()
    {
        lock (_gate)
        {
            while (_items.Count == 0)
            {
                if (_closed) return null;
                Monitor.Wait(_gate);
            }
            return _items.Dequeue().Item;
        }
    }

    /// <summary>Libère la place d'un élément une fois son traitement fini.</summary>
    public void Release(long bytes)
    {
        lock (_gate)
        {
            _bytes -= bytes;
            Monitor.PulseAll(_gate);
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            Monitor.PulseAll(_gate);
        }
    }
}
