using System.Collections.Concurrent;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;

namespace PcSwitch.Core.Engine;

/// <summary>
/// Crée les dossiers sur le nouveau PC. Un dossier déjà présent est réutilisé (on y ajoute les fichiers).
/// Si le nom est pris par un fichier, ou par un lien qui mènerait hors de la destination, un autre nom est choisi.
/// </summary>
internal sealed class DestinationDirectories(IReadOnlyDictionary<int, string> bases, DestinationFileSystem fs, TransferJournal journal)
{
    private readonly ConcurrentDictionary<(int Root, string Path), string> _known = new();
    private readonly Lock _gate = new();

    public string BaseOf(int rootId) => bases.TryGetValue(rootId, out string? path)
        ? path
        : throw new InvalidDataException($"Aucune destination prévue pour l'ensemble {rootId}.");

    /// <summary>Rend le chemin relatif réel du dossier (déjà validé par <see cref="PathGuard"/>), en le créant au besoin.</summary>
    public string Ensure(int rootId, string safeRelative)
    {
        if (_known.TryGetValue((rootId, safeRelative), out string? actual)) return actual;
        lock (_gate) return Resolve(rootId, safeRelative);
    }

    private string Resolve(int rootId, string safeRelative)
    {
        if (_known.TryGetValue((rootId, safeRelative), out string? actual)) return actual;
        string root = BaseOf(rootId);
        if (safeRelative.Length == 0)
        {
            fs.CreateDirectory(root);
            actual = "";
        }
        else
        {
            string parent = Resolve(rootId, LongPath.DirectoryOf(safeRelative));
            string name = LongPath.NameOf(safeRelative);
            for (int attempt = 0; ; attempt++)
            {
                if (attempt > 1000) throw new IOException("Trop de dossiers portent déjà ce nom : " + safeRelative);
                string candidate = ConflictNamer.ForDirectory(name, attempt);
                actual = parent.Length == 0 ? candidate : parent + "\\" + candidate;
                string full = PathGuard.CombineInside(root, actual);
                var info = fs.Probe(full);
                if (info.IsPlainDirectory) break;
                if (info.Exists) continue;
                fs.CreateDirectory(full);
                journal.SaveDirectoryCreated(rootId, safeRelative);
                break;
            }
        }
        _known[(rootId, safeRelative)] = actual;
        return actual;
    }

    /// <summary>Comme <see cref="Ensure"/>, mais sans rien créer : null si le dossier n'existe pas (encore).</summary>
    public string? Find(int rootId, string safeRelative)
    {
        if (_known.TryGetValue((rootId, safeRelative), out string? known)) return known;
        if (safeRelative.Length == 0) return "";
        if (Find(rootId, LongPath.DirectoryOf(safeRelative)) is not { } parent) return null;
        string name = LongPath.NameOf(safeRelative);
        for (int attempt = 0; attempt <= 1000; attempt++)
        {
            string candidate = ConflictNamer.ForDirectory(name, attempt);
            string actual = parent.Length == 0 ? candidate : parent + "\\" + candidate;
            var info = fs.Probe(PathGuard.CombineInside(BaseOf(rootId), actual));
            if (info.IsPlainDirectory) return actual;
            if (!info.Exists) return null;
        }
        return null;
    }

    public string FullPath(int rootId, string actualRelative) => LongPath.Combine(LongPath.Normalize(BaseOf(rootId)), actualRelative);
}
