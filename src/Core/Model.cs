using PcSwitch.Core.Scan;

namespace PcSwitch.Core;

/// <summary>Nature d'un ensemble de fichiers proposé au transfert.</summary>
public enum RootKind
{
    Desktop = 1,
    Documents = 2,
    Pictures = 3,
    Videos = 4,
    Music = 5,
    Downloads = 6,
    SavedGames = 7,
    SteamGame = 8,
    Disk = 9,
    Folder = 10,

    /// <summary>Favoris des navigateurs, préparés par PC Switch.</summary>
    Bookmarks = 11,

    /// <summary>Image du fond d'écran.</summary>
    Wallpaper = 12,

    /// <summary>Liste des logiciels à réinstaller.</summary>
    Software = 13,

    /// <summary>Captures d'écran et sauvegardes gardées par Steam.</summary>
    SteamData = 14,
}

public static class RootKinds
{
    public static KnownFolder? ToKnownFolder(RootKind kind) => kind switch
    {
        RootKind.Desktop => KnownFolder.Desktop,
        RootKind.Documents => KnownFolder.Documents,
        RootKind.Pictures => KnownFolder.Pictures,
        RootKind.Videos => KnownFolder.Videos,
        RootKind.Music => KnownFolder.Music,
        RootKind.Downloads => KnownFolder.Downloads,
        RootKind.SavedGames => KnownFolder.SavedGames,
        _ => null,
    };

    /// <summary>Préparé par PC Switch dans son dossier de travail : l'emplacement sur l'ancien PC n'a aucun intérêt pour l'utilisateur.</summary>
    public static bool IsPrepared(RootKind kind) => kind is RootKind.Bookmarks or RootKind.Wallpaper or RootKind.Software;
}

/// <summary>Un fichier de la liste à transférer. Dates au format brut de Windows (FILETIME, UTC).</summary>
public sealed record ManifestFile(long Id, int RootId, string Path, long Size, long LastWriteTime, long CreationTime, uint Attributes);

public sealed record ManifestDirectory(long Id, int RootId, string Path, long LastWriteTime, long CreationTime, uint Attributes);

public sealed record SkippedItem(long Id, int RootId, string Path, bool IsDirectory, long Size, Reason Reason);

/// <summary>Ensemble de fichiers sur l'ancien PC, avec son emplacement réel.</summary>
public sealed record SourceRoot
{
    public required int Id { get; init; }
    public required RootKind Kind { get; init; }
    public required string Label { get; init; }
    public required string BasePath { get; init; }
    public IReadOnlyList<string>? Include { get; init; }
    public bool Selected { get; init; }
    public ScanTotals Totals { get; init; } = new();
}

/// <summary>Ensemble de fichiers vu du nouveau PC : l'emplacement d'origine n'est donné que pour le rapport.</summary>
public sealed record TransferRoot(int Id, RootKind Kind, string Label, string OriginalPath, long Files, long Bytes);

public enum FileState
{
    /// <summary>Pas encore copié.</summary>
    Pending = 0,

    /// <summary>Copie commencée : le journal connaît le dernier bloc validé.</summary>
    InProgress = 1,

    /// <summary>Empreinte vérifiée, nom définitif en cours d'attribution.</summary>
    Verified = 2,

    /// <summary>Copié et vérifié.</summary>
    Copied = 3,

    /// <summary>Déjà présent à l'identique : ignoré.</summary>
    Identical = 4,

    /// <summary>Échec : figure dans le rapport avec sa raison.</summary>
    Failed = 5,

    /// <summary>Volontairement non copié, par exemple un fichier resté dans le cloud. Figure aussi dans le rapport.</summary>
    NotCopied = 6,
}
