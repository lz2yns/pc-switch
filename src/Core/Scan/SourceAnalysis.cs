using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Scan;

/// <summary>
/// Analyse les éléments proposés l'un après l'autre, en arrière-plan. Un dossier ajouté ou retiré par l'utilisateur
/// fait refaire l'analyse de l'élément qui le contient, pour que rien ne soit compté (ni copié) deux fois.
/// </summary>
public sealed class SourceAnalysis : IDisposable
{
    private readonly SourceManifest _manifest;
    private readonly ExclusionRules _rules;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, SourceProposal> _proposals = [];
    private readonly LinkedList<int> _waiting = [];
    private readonly HashSet<int> _toForget = [];
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private CancellationTokenSource? _current;
    private int _currentId;
    private bool _suspended, _stopped;

    public SourceAnalysis(SourceManifest manifest, ExclusionRules rules)
    {
        _manifest = manifest;
        _rules = rules;
        _thread = new Thread(Loop) { IsBackground = true, Name = "PC Switch - analyse", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>Avancement d'un élément : numéro, totaux, terminé ou non. Appelé depuis l'arrière-plan.</summary>
    public event Action<int, ScanTotals, bool>? Progressed;

    /// <summary>La liste ne peut plus être écrite (disque de l'ancien PC plein, par exemple). L'analyse est suspendue.</summary>
    public event Action<Exception>? Failed;

    public void Add(params IReadOnlyList<SourceProposal> proposals)
    {
        lock (_gate)
        {
            foreach (var proposal in proposals) _proposals[proposal.Id] = proposal;
            UpdateCategories();
            foreach (var proposal in proposals) Enqueue(proposal.Id);
            // Un dossier analysé avant qu'un autre, situé dedans, ne soit proposé à part est à revoir.
            RescanAround(proposals);
        }
        _wake.Set();
    }

    public void Remove(int id)
    {
        lock (_gate)
        {
            if (!_proposals.Remove(id, out var proposal)) return;
            _waiting.Remove(id);
            _toForget.Add(id);
            if (_currentId == id) _current?.Cancel();
            UpdateCategories();
            RescanAround([proposal]);
        }
        _wake.Set();
    }

    /// <summary>Libère le disque pendant le transfert. L'analyse pourra reprendre si l'utilisateur doit revoir ses choix.</summary>
    public void Suspend()
    {
        lock (_gate)
        {
            _suspended = true;
            if (_currentId != 0 && !_waiting.Contains(_currentId)) _waiting.AddFirst(_currentId);
            _current?.Cancel();
        }
        // On attend que l'analyse en cours ait vraiment lâché la liste.
        while (true)
        {
            lock (_gate) if (_currentId == 0) return;
            Thread.Sleep(5);
        }
    }

    public void Resume()
    {
        lock (_gate) _suspended = false;
        _wake.Set();
    }

    /// <summary>Note ce qui est coché, et explique dans la liste pourquoi le reste n'est pas copié. L'analyse doit être suspendue.</summary>
    public void Select(IReadOnlySet<int> chosen)
    {
        SourceProposal[] all;
        lock (_gate) all = [.. _proposals.Values];
        foreach (var root in _manifest.Roots) _manifest.SaveRoot(root with { Selected = chosen.Contains(root.Id) });
        var empty = _manifest.Roots.Where(r => r.Totals.IsEmpty).Select(r => r.Id).ToHashSet();
        var copied = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var proposal in all)
            // Un élément vide n'a rien à copier : le dire « pas coché » n'aurait pas de sens.
            foreach (string place in proposal.Places) copied[place] = chosen.Contains(proposal.Id) || empty.Contains(proposal.Id);
        foreach (var outer in all.Where(p => chosen.Contains(p.Id)))
            _manifest.ExplainCovered(outer.Id, path => copied.GetValueOrDefault(LongPath.Combine(outer.Path, path)) ? Reason.CoveredElsewhere : Reason.NotChosen);
    }

    private void UpdateCategories() => _rules.SetCategories(_proposals.Values.SelectMany(p => p.Places));

    private void Enqueue(int id)
    {
        if (!_waiting.Contains(id)) _waiting.AddLast(id);
        if (_currentId == id) _current?.Cancel();
    }

    /// <summary>Refait l'analyse des autres éléments qui contiennent ceux-ci.</summary>
    private void RescanAround(IReadOnlyList<SourceProposal> changed)
    {
        string[] places = [.. changed.SelectMany(p => p.Places)];
        foreach (var other in _proposals.Values.ExceptBy(changed.Select(p => p.Id), p => p.Id).ToList())
            if (other.Places.Any(outer => places.Any(inner => LongPath.IsSameOrInside(inner, outer)))) Enqueue(other.Id);
    }

    private void Loop()
    {
        while (true)
        {
            SourceProposal? next = null;
            int forget = 0;
            CancellationToken ct = default;
            lock (_gate)
            {
                if (_stopped) return;
                if (_toForget.Count > 0)
                {
                    forget = _toForget.First();
                    _toForget.Remove(forget);
                }
                else if (!_suspended && _waiting.First is { } first)
                {
                    _waiting.RemoveFirst();
                    next = _proposals[first.Value];
                    _currentId = next.Id;
                    _current = new CancellationTokenSource();
                    ct = _current.Token;
                }
            }
            try
            {
                if (forget != 0) _manifest.RemoveRoot(forget);
                else if (next is not null) Scan(next, ct);
                else _wake.WaitOne();
            }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            {
                Log.Write("Analyse interrompue", e);
                lock (_gate)
                {
                    _suspended = true;
                    if (next is not null && _proposals.ContainsKey(next.Id) && !_waiting.Contains(next.Id)) _waiting.AddFirst(next.Id);
                }
                Failed?.Invoke(e);
            }
        }
    }

    private void Scan(SourceProposal proposal, CancellationToken ct)
    {
        try
        {
            _manifest.RemoveRoot(proposal.Id);
            long lastReport = 0;
            var totals = new SourceScanner(_rules).Scan(new ScanRoot { Id = proposal.Id, BasePath = proposal.Path, Include = proposal.Include }, _manifest, t =>
            {
                long now = Environment.TickCount64;
                if (now - lastReport < 150) return;
                lastReport = now;
                Progressed?.Invoke(proposal.Id, t with { }, false);
            }, ct);
            foreach (var part in proposal.Unreadable) _manifest.AddSkipped(proposal.Id, part.Name, false, 0, part.Reason);
            totals.Unreadable += proposal.Unreadable.Count;
            _manifest.SaveRoot(new SourceRoot { Id = proposal.Id, Kind = proposal.Kind, Label = proposal.Label, BasePath = proposal.Path, Include = proposal.Include, Totals = totals });
            // Remis dans la file entre-temps : le résultat est déjà périmé.
            bool stale;
            lock (_gate) stale = _waiting.Contains(proposal.Id) || !_proposals.ContainsKey(proposal.Id);
            if (!stale) Progressed?.Invoke(proposal.Id, totals, true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_gate)
            {
                _currentId = 0;
                _current?.Dispose();
                _current = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            _current?.Cancel();
        }
        _wake.Set();
        _thread.Join();
    }
}
