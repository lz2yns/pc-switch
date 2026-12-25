namespace PcSwitch.Core.Journal;

/// <summary>Recopie locale de la liste de l'ancien PC vers le journal du nouveau (même contenu que l'envoi par le réseau).</summary>
public static class ManifestTransfer
{
    public const int PageSize = 1000;

    public static IReadOnlyList<TransferRoot> Describe(IEnumerable<SourceRoot> roots) =>
        [.. roots.Where(r => r.Selected).Select(r => new TransferRoot(r.Id, r.Kind, r.Label, r.BasePath, r.Totals.Files, r.Totals.Bytes))];

    public static void CopyLocally(SourceManifest manifest, TransferJournal journal)
    {
        journal.SaveRoots(Describe(manifest.Roots));
        Pump(journal.LastDirectoryId, manifest.SelectedDirectoriesAfter, journal.AddDirectories, d => d.Id);
        Pump(journal.LastSkippedId, manifest.SelectedSkippedAfter, journal.AddSkipped, s => s.Id);
        Pump(journal.LastFileId, manifest.SelectedFilesAfter, journal.AddFiles, f => f.Id);
    }

    private static void Pump<T>(long last, Func<long, int, List<T>> read, Action<IReadOnlyList<T>> write, Func<T, long> id)
    {
        while (read(last, PageSize) is { Count: > 0 } page)
        {
            write(page);
            last = id(page[^1]);
        }
    }
}
