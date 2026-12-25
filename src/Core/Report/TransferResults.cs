using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Report;

public sealed record ResultPlace(string Label, string Path, long Files);

public sealed record ResultFailure(string Where, string Path, string Reason)
{
    /// <summary>Ce que lit un lecteur d'écran en arrivant sur la ligne.</summary>
    public override string ToString() => $"{Path}. {Where} : {Reason}";
}

/// <summary>Le bilan affiché à la fin, tiré du journal. Le rapport complet est enregistré en même temps.</summary>
public sealed record TransferResults
{
    /// <summary>L'écran ne montre que les premières erreurs ; le rapport les contient toutes.</summary>
    public const int ShownFailures = 100;

    public required Balance Balance { get; init; }

    /// <summary>Fichiers en erreur, puis éléments illisibles dès l'analyse.</summary>
    public IReadOnlyList<ResultFailure> Failures { get; init; } = [];
    public IReadOnlyList<ResultPlace> Places { get; init; } = [];
    public long RenamedFiles { get; init; }

    /// <summary>Ce qu'il reste à faire à la main.</summary>
    public IReadOnlyList<NextStep> NextSteps { get; init; } = [];

    /// <summary>Rapport déjà enregistré, ou null si l'écriture a échoué (disque plein…).</summary>
    public string? ReportFile { get; init; }

    /// <summary>Contenu du rapport, gardé en mémoire seulement s'il n'a pas pu être enregistré.</summary>
    public byte[]? UnsavedReport { get; init; }

    /// <param name="folder">Où enregistrer le rapport.</param>
    /// <param name="previousReport">Rapport de ce même transfert à remplacer (après « Réessayer les erreurs »).</param>
    public static TransferResults Read(TransferJournal journal, ReportDetails details, string folder, string? previousReport)
    {
        var roots = journal.ReadRoots().ToDictionary(r => r.Id);
        var failures = new List<ResultFailure>();
        void Add(int rootId, string path, Reason reason)
        {
            string label = roots.TryGetValue(rootId, out var root) ? root.Label : "";
            if (failures.Count < ShownFailures) failures.Add(new ResultFailure(label, path.Length == 0 ? label : path, Reasons.Describe(reason)));
        }
        journal.Visit(FileState.Failed, f => Add(f.RootId, f.Path, f.Reason));
        var balance = Balance.Of(journal);
        if (balance.Unreadable > 0)
            foreach (var item in journal.ReadSkipped().Where(s => Reasons.IsError(s.Reason))) Add(item.RootId, item.Path, item.Reason);
        var results = new TransferResults
        {
            Balance = balance,
            Failures = failures,
            Places = [.. ReadPlaces(journal, roots)],
            RenamedFiles = journal.ReadRenamed().Count,
            NextSteps = details.NextSteps,
        };
        try
        {
            return results with { ReportFile = Save(journal, details, folder, previousReport) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Enregistrement du rapport", e);
            using var memory = new MemoryStream();
            HtmlReport.Write(memory, journal, details);
            return results with { UnsavedReport = memory.ToArray() };
        }
    }

    /// <summary>Un emplacement par élément. Les jeux Steam, souvent nombreux, tiennent en une ligne par bibliothèque.</summary>
    private static IEnumerable<ResultPlace> ReadPlaces(TransferJournal journal, Dictionary<int, TransferRoot> roots)
    {
        var places = journal.ReadDestinations().Where(d => roots.ContainsKey(d.Key)).OrderBy(d => d.Key).Select(d => (Root: roots[d.Key], Path: LongPath.Strip(d.Value))).ToList();
        foreach (var (root, path) in places.Where(p => p.Root.Kind != RootKind.SteamGame)) yield return new ResultPlace(root.Label, path, root.Files);
        foreach (var library in places.Where(p => p.Root.Kind == RootKind.SteamGame).GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase))
            yield return new ResultPlace(library.Count() == 1 ? library.First().Root.Label : $"{Fr.Number(library.Count())} jeux Steam", library.Key, library.Sum(p => p.Root.Files));
    }

    private static string Save(TransferJournal journal, ReportDetails details, string folder, string? previousReport)
    {
        Directory.CreateDirectory(folder);
        string name = SuggestedName(details.When);
        string wanted = Path.Combine(folder, name + ".html");
        string file = wanted;
        for (int i = 2; File.Exists(file); i++) file = Path.Combine(folder, $"{name} ({i}).html");
        HtmlReport.Write(file, journal, details);
        // L'ancienne version ne part qu'une fois la nouvelle bien écrite.
        if (previousReport is null || !File.Exists(previousReport)) return file;
        try
        {
            File.Delete(previousReport);
            if (file == wanted || File.Exists(wanted)) return file;
            // Elle portait le même nom : la nouvelle le reprend, au lieu d'un « (2) » sans numéro 1.
            File.Move(file, wanted);
            return wanted;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // L'ancienne version est ouverte ailleurs : les deux restent, la nouvelle est complète.
            Log.Write("Remplacement du rapport", e);
            return file;
        }
    }

    public static string SuggestedName(DateTime when) => "Rapport PC Switch du " + when.ToString("yyyy-MM-dd 'à' HH'h'mm", Fr.Culture);
}
