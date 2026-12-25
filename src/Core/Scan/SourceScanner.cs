using PcSwitch.Core.IO;

namespace PcSwitch.Core.Scan;

/// <summary>Un ensemble de fichiers à analyser : un dossier, et éventuellement une partie seulement de son contenu.</summary>
public sealed record ScanRoot
{
    public required int Id { get; init; }
    public required string BasePath { get; init; }

    /// <summary>Chemins relatifs à inclure (fichiers ou dossiers). Null = tout le dossier.</summary>
    public IReadOnlyList<string>? Include { get; init; }
}

/// <summary>Reçoit ce que trouve l'analyse.</summary>
public interface IScanSink
{
    void AddFile(int rootId, string relativePath, long size, long lastWriteTime, long creationTime, uint attributes);
    void AddDirectory(int rootId, string relativePath, long lastWriteTime, long creationTime, uint attributes);
    void AddSkipped(int rootId, string relativePath, bool isDirectory, long size, Reason reason);
}

public sealed record ScanTotals
{
    public long Files { get; set; }
    public long Bytes { get; set; }
    public long OnlineOnlyFiles { get; set; }
    public long OnlineOnlyBytes { get; set; }
    public long Unreadable { get; set; }

    /// <summary>Rien à copier, et rien à signaler non plus.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Files == 0 && OnlineOnlyFiles == 0 && Unreadable == 0;
}

/// <summary>
/// Parcourt les dossiers de l'ancien PC sans jamais ouvrir un fichier : seules les informations du dossier sont lues.
/// Les liens et jonctions ne sont pas suivis, donc aucune boucle n'est possible.
/// </summary>
public sealed class SourceScanner(ExclusionRules rules)
{
    public ScanTotals Scan(ScanRoot root, IScanSink sink, Action<ScanTotals>? progress = null, CancellationToken ct = default)
    {
        var totals = new ScanTotals();
        string basePath = LongPath.Normalize(root.BasePath);
        var pending = new Stack<string>();
        if (root.Include is null)
        {
            pending.Push("");
        }
        else
        {
            foreach (string relative in root.Include)
            {
                var info = Probe(LongPath.Combine(basePath, relative));
                if (info is null) continue;
                Visit(root.Id, basePath, LongPath.DirectoryOf(relative), info.Value, sink, totals, pending, own: true);
            }
        }

        var items = new List<DirectoryItem>();
        while (pending.TryPop(out string? directory))
        {
            ct.ThrowIfCancellationRequested();
            int error = DirectoryLister.List(LongPath.Combine(basePath, directory), items, out var self);
            if (directory.Length > 0 && self is { } exact) sink.AddDirectory(root.Id, directory, exact.LastWriteTime, exact.CreationTime, exact.Attributes);
            if (error != 0)
            {
                // Dossier illisible (accès refusé, disque abîmé…) : jamais passé sous silence.
                totals.Unreadable++;
                sink.AddSkipped(root.Id, directory, true, 0, error == IoErrors.AccessDenied ? Reason.AccessDenied : IoErrors.ReadReason(error));
            }
            foreach (var item in items) Visit(root.Id, basePath, directory, item, sink, totals, pending);
            progress?.Invoke(totals);
        }
        return totals;
    }

    private void Visit(int rootId, string basePath, string directory, in DirectoryItem item, IScanSink sink, ScanTotals totals, Stack<string> pending, bool own = false)
    {
        string relative = directory.Length == 0 ? item.Name : directory + "\\" + item.Name;
        string full = LongPath.Combine(basePath, relative);

        if (item.IsLink)
        {
            sink.AddSkipped(rootId, relative, item.IsDirectory, 0, Reason.LinkNotFollowed);
            return;
        }
        if (!IsWellFormed(item.Name))
        {
            // Demi-emoji laissé par un programme qui a tronqué le nom : il ne peut être ni enregistré ni transmis tel quel.
            totals.Unreadable++;
            sink.AddSkipped(rootId, relative, item.IsDirectory, item.IsDirectory ? 0 : item.Size, Reason.UnreadableName);
            return;
        }
        if (item.IsDirectory)
        {
            var reason = rules.CheckDirectory(full, item.Name, own);
            if (reason != Reason.None)
            {
                sink.AddSkipped(rootId, relative, true, 0, reason);
                return;
            }
            pending.Push(relative);
            return;
        }

        var fileReason = rules.CheckFile(full, item.Name, own);
        if (fileReason != Reason.None)
        {
            sink.AddSkipped(rootId, relative, false, item.Size, fileReason);
            return;
        }
        if (item.IsOnlineOnly)
        {
            totals.OnlineOnlyFiles++;
            totals.OnlineOnlyBytes += item.Size;
            sink.AddSkipped(rootId, relative, false, item.Size, Reason.OnlineOnly);
            return;
        }
        totals.Files++;
        totals.Bytes += item.Size;
        sink.AddFile(rootId, relative, item.Size, item.LastWriteTime, item.CreationTime, item.Attributes);
    }

    private static bool IsWellFormed(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            if (!char.IsSurrogate(name[i])) continue;
            if (!char.IsHighSurrogate(name[i]) || i + 1 == name.Length || !char.IsLowSurrogate(name[i + 1])) return false;
            i++;
        }
        return true;
    }

    private static DirectoryItem? Probe(string path)
    {
        var items = new List<DirectoryItem>();
        string? parent = Path.GetDirectoryName(path);
        if (parent is null || DirectoryLister.List(parent, items) != 0) return null;
        string name = Path.GetFileName(path);
        foreach (var item in items)
            if (item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return item;
        return null;
    }
}
