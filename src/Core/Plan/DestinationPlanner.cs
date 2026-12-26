using PcSwitch.Core.IO;
using PcSwitch.Core.Scan;

namespace PcSwitch.Core.Plan;

/// <summary>Un disque où l'on peut ranger des fichiers.</summary>
public sealed record LocalDrive(string Root, string Label, long Free, long Total);

/// <summary>Un endroit choisi pour un ensemble de fichiers.</summary>
/// <param name="KeptOutOfCloud">Le dossier normal est dans OneDrive : on range à côté pour que rien ne parte sur Internet.</param>
/// <param name="FolderMissing">Windows ne trouve pas le dossier normal (déplacé sur un disque débranché, par exemple) : on range aussi à côté.</param>
public sealed record Placement(string Path, bool KeptOutOfCloud, bool FolderMissing = false);

/// <summary>
/// Décide où ranger chaque ensemble sur le nouveau PC. Les dossiers personnels sont demandés à Windows :
/// le nom d'utilisateur peut être différent sur les deux PC.
/// </summary>
public sealed class DestinationPlanner(IKnownFolders folders)
{
    /// <summary>Dossier qui reçoit ce qui n'a pas d'emplacement évident.</summary>
    public const string CommonFolder = "Ancien PC";

    /// <summary>Marge gardée libre : on ne remplit jamais un disque à plus de 90 % de sa place libre actuelle.</summary>
    public const double UsableShare = 0.90;

    /// <summary>Dossiers « steamapps » de ce PC, celui de Steam lui-même en premier. Vide si Steam n'est pas installé.</summary>
    public Func<IReadOnlyList<string>> SteamLibraries { get; init; } = () => [];

    public Func<IReadOnlyList<LocalDrive>> ReadDrives { get; init; } = DriveList.Fixed;

    private string Profile => folders.FindOrCreate(KnownFolder.Profile);

    /// <summary>Emplacement d'un ensemble.</summary>
    /// <param name="label">Nom donné par l'ancien PC ; nettoyé avant usage.</param>
    /// <param name="otherDrive">Autre disque choisi par l'utilisateur, ou null pour l'emplacement normal.</param>
    /// <param name="taken">Emplacements déjà attribués, pour ne pas mélanger deux dossiers du même nom.</param>
    public Placement Place(RootKind kind, string label, string originalPath, string? otherDrive, ISet<string> taken)
    {
        // Tous les jeux d'un disque vont dans la même bibliothèque, chacun dans son dossier.
        if (kind == RootKind.SteamGame) return new Placement(SteamLibraryOn(otherDrive), false);

        bool outOfCloud = false, missing = false;
        if (otherDrive is null && RootKinds.ToKnownFolder(kind) is { } known)
        {
            string? normal = FindNormal(known);
            if (normal is not null && !folders.IsInCloud(normal)) return new Placement(normal, false);
            (outOfCloud, missing) = (normal is not null, normal is null);
        }
        string common = LongPath.Combine(otherDrive is null ? Profile : LongPath.Normalize(otherDrive), CommonFolder);

        string name = FolderName(kind, label, originalPath);
        for (int i = 1; ; i++)
        {
            string path = LongPath.Combine(common, i == 1 ? name : $"{name} ({i})");
            if (taken.Add(path)) return new Placement(path, outOfCloud, missing);
        }
    }

    /// <summary>Un seul dossier introuvable ne doit pas empêcher de recevoir tout le reste.</summary>
    private string? FindNormal(KnownFolder folder)
    {
        try
        {
            return folders.FindOrCreate(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.WriteRepeated("Dossier personnel " + folder, e);
            return null;
        }
    }

    private string SteamLibraryOn(string? otherDrive)
    {
        var libraries = SteamLibraries();
        if (otherDrive is null && libraries.Count > 0) return libraries[0];
        string drive = otherDrive is null ? Path.GetPathRoot(Profile)! : LongPath.Normalize(otherDrive);
        // Steam n'accepte qu'une bibliothèque par disque, et lui donne ce nom quand il la crée.
        return libraries.FirstOrDefault(l => LongPath.IsSameOrInside(l, drive)) ?? LongPath.Combine(drive, @"SteamLibrary\steamapps");
    }

    private static string FolderName(RootKind kind, string label, string originalPath)
    {
        string wanted = kind switch
        {
            RootKind.Desktop => "Bureau",
            RootKind.Documents => "Documents",
            RootKind.Pictures => "Images",
            RootKind.Videos => "Vidéos",
            RootKind.Music => "Musique",
            RootKind.Downloads => "Téléchargements",
            RootKind.SavedGames => "Parties enregistrées",
            RootKind.Bookmarks => "Favoris des navigateurs",
            RootKind.Wallpaper => "Fond d'écran",
            RootKind.Software => "Liste des logiciels",
            RootKind.SteamData => "Captures et sauvegardes Steam",
            RootKind.Disk when originalPath is [var letter, ':', ..] && char.IsAsciiLetter(letter) => "Disque " + char.ToUpperInvariant(letter),
            RootKind.Folder => LongPath.NameOf(originalPath.TrimEnd('\\')),
            _ => label,
        };
        return !wanted.Contains('\\') && PathGuard.TryValidate(wanted, out string safe, out _) ? safe : "Dossier";
    }

    /// <summary>Disque utilisé par défaut pour une catégorie, annoncé à l'ancien PC pour le calcul de place.</summary>
    public (string DriveRoot, bool KeptOutOfCloud, bool FolderMissing) DefaultDrive(RootKind kind)
    {
        var place = Place(kind, "x", @"X:\x", null, new HashSet<string>());
        return (Path.GetPathRoot(LongPath.Normalize(place.Path)) ?? "", place.KeptOutOfCloud, place.FolderMissing);
    }

    /// <summary>Vérifie la place disque par disque. Rend le premier disque trop petit, ou null si tout tient.</summary>
    public static LocalDrive? FirstTooSmall(IEnumerable<LocalDrive> drives, IEnumerable<(string DriveRoot, long Bytes)> needs)
    {
        var byDrive = needs.GroupBy(n => n.DriveRoot, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(n => n.Bytes), StringComparer.OrdinalIgnoreCase);
        return drives.FirstOrDefault(d => byDrive.TryGetValue(d.Root, out long bytes) && !Fits(bytes, d.Free));
    }

    public static bool Fits(long bytes, long free) => bytes <= free * UsableShare;
}

public static class DriveList
{
    /// <summary>Disques internes et externes utilisables, sans les lecteurs réseau, CD et disques trop petits pour Windows ou des données.</summary>
    public static IReadOnlyList<LocalDrive> Fixed()
    {
        var drives = new List<LocalDrive>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                drives.Add(new LocalDrive(drive.Name.ToUpperInvariant(), drive.VolumeLabel, drive.AvailableFreeSpace, drive.TotalSize));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Write("Disque " + drive.Name, e);
            }
        }
        return drives;
    }
}
