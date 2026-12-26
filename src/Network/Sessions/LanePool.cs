using PcSwitch.Core.Engine;

namespace PcSwitch.Network.Sessions;

/// <summary>
/// Flux de données ouverts par l'ancien PC, remis au moteur au fur et à mesure de ses besoins.
/// </summary>
internal sealed class LanePool(Action<int> announce) : ILaneSource
{
    private readonly Lock _gate = new();
    private readonly Queue<SecureStream> _waiting = new();
    private readonly List<SecureStream> _all = [];
    private readonly SemaphoreSlim _available = new(0);
    private bool _open;

    /// <summary>Nombre de flux voulus en ce moment (0 = en pause).</summary>
    public int Target { get; private set; }

    /// <summary>Dernière fois que du contenu est arrivé, 0 s'il n'y a aucun flux.</summary>
    public long LastReceived
    {
        get { lock (_gate) return _all.Count == 0 ? 0 : _all.Max(s => s.LastReceived); }
    }

    /// <summary>Le moteur démarre : les flux sont de nouveau acceptés.</summary>
    public void Open()
    {
        lock (_gate) _open = true;
    }

    /// <summary>Plus aucun flux n'est voulu : tous sont fermés.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _open = false;
            Target = 0;
        }
        announce(0);
        DropAll();
    }

    public void Add(SecureStream stream)
    {
        lock (_gate)
        {
            if (_open)
            {
                _all.RemoveAll(s => !s.IsOpen);
                _all.Add(stream);
                _waiting.Enqueue(stream);
                _available.Release();
                return;
            }
        }
        stream.Dispose();
    }

    /// <summary>La liaison est perdue : le moteur rend ce qu'il attendait et patiente jusqu'aux prochains flux.</summary>
    public void DropAll()
    {
        SecureStream[] open;
        lock (_gate)
        {
            open = [.. _all];
            _all.Clear();
        }
        foreach (var stream in open) stream.Dispose();
    }

    Stream ILaneSource.Open(CancellationToken ct)
    {
        while (true)
        {
            _available.Wait(ct);
            lock (_gate)
                if (_waiting.TryDequeue(out var stream) && stream.IsOpen) return stream;
        }
    }

    public void SetTarget(int lanes)
    {
        lock (_gate)
        {
            if (!_open) return;
            Target = lanes;
        }
        announce(lanes);
    }
}
