namespace PcSwitch.Core.IO;

/// <summary>
/// Chemins « étendus » (\\?\) : ils lèvent la limite de 260 caractères et empêchent Windows
/// de réinterpréter un nom (point ou espace final, par exemple).
/// </summary>
public static class LongPath
{
    private const string Prefix = @"\\?\";
    private const string UncPrefix = @"\\?\UNC\";

    public static string Extend(string absolutePath)
    {
        if (absolutePath.StartsWith(Prefix, StringComparison.Ordinal)) return absolutePath;
        if (absolutePath.StartsWith(@"\\", StringComparison.Ordinal)) return UncPrefix + absolutePath[2..];
        if (absolutePath.Length < 3 || absolutePath[1] != ':' || absolutePath[2] != '\\')
            throw new ArgumentException("Chemin absolu attendu : " + absolutePath, nameof(absolutePath));
        return Prefix + absolutePath;
    }

    /// <summary>Forme lisible, pour l'affichage et les rapports.</summary>
    public static string Strip(string path)
    {
        if (path.StartsWith(UncPrefix, StringComparison.OrdinalIgnoreCase)) return @"\\" + path[UncPrefix.Length..];
        return path.StartsWith(Prefix, StringComparison.Ordinal) ? path[Prefix.Length..] : path;
    }

    /// <summary>Assemble un dossier et un chemin relatif déjà contrôlé, sans normalisation.</summary>
    public static string Combine(string directory, string relative)
    {
        if (relative.Length == 0) return directory;
        return directory.EndsWith('\\') ? directory + relative : directory + "\\" + relative;
    }

    /// <summary>Partie « dossier » d'un chemin relatif ("" à la racine).</summary>
    public static string DirectoryOf(string relative)
    {
        int cut = relative.LastIndexOf('\\');
        return cut < 0 ? "" : relative[..cut];
    }

    public static string NameOf(string relative)
    {
        int cut = relative.LastIndexOf('\\');
        return cut < 0 ? relative : relative[(cut + 1)..];
    }

    /// <summary>Chemin absolu normalisé, sans barre finale (sauf racine d'un disque).</summary>
    public static string Normalize(string path)
    {
        string full = Path.GetFullPath(Strip(path));
        string root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd('\\') : full;
    }

    public static bool IsVolumeRoot(string normalized) => normalized.Length == 3 && normalized[1] == ':' && normalized[2] == '\\';

    /// <summary>Vrai si <paramref name="path"/> est <paramref name="parent"/> ou se trouve dedans.</summary>
    public static bool IsSameOrInside(string path, string parent)
    {
        string p = Normalize(path), q = Normalize(parent);
        if (p.Equals(q, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = q.EndsWith('\\') ? q : q + "\\";
        return p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
