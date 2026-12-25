using System.Buffers;

namespace PcSwitch.Core.IO;

/// <summary>
/// Contrôle des chemins reçus de l'autre PC. Le récepteur n'accepte que des chemins relatifs « simples » :
/// ni lecteur, ni « .. », ni flux caché, ni caractère de contrôle. Tout le reste est refusé.
/// </summary>
public static class PathGuard
{
    private const int MaxPathLength = 32_000;
    private const int MaxNameLength = 255;

    private static readonly SearchValues<char> Forbidden = SearchValues.Create("/:*?\"<>|");

    /// <summary>
    /// Valide un chemin relatif. En cas de succès, <paramref name="safe"/> contient le chemin à utiliser :
    /// identique, sauf pour les rares noms que Windows ne sait pas gérer (« NUL.txt », « nom. »), complétés par « _ ».
    /// </summary>
    public static bool TryValidate(string? relative, out string safe, out string problem)
    {
        safe = "";
        if (string.IsNullOrEmpty(relative)) return Refuse(out problem, "chemin vide");
        if (relative.Length > MaxPathLength) return Refuse(out problem, "chemin trop long");
        if (relative[0] == '\\') return Refuse(out problem, "chemin absolu");
        if (relative.AsSpan().ContainsAny(Forbidden)) return Refuse(out problem, "caractère interdit");
        foreach (char c in relative)
            if (c < ' ') return Refuse(out problem, "caractère de contrôle");

        string[] parts = relative.Split('\\');
        bool adjusted = false;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0) return Refuse(out problem, "nom de dossier vide");
            if (part.Length > MaxNameLength) return Refuse(out problem, "nom trop long");
            // « . », « .. » et leurs variantes « ... » ou « .. . » : remontée de dossier.
            if (part.AsSpan().Trim(". ").IsEmpty) return Refuse(out problem, "remontée de dossier");
            string usable = MakeUsable(part);
            if (!ReferenceEquals(usable, part))
            {
                parts[i] = usable;
                adjusted = true;
            }
        }
        safe = adjusted ? string.Join('\\', parts) : relative;
        problem = "";
        return true;
    }

    /// <summary>Assemble le dossier de destination et un chemin déjà validé, puis revérifie qu'on n'en sort pas.</summary>
    public static string CombineInside(string baseDirectory, string safeRelative)
    {
        string root = LongPath.Normalize(baseDirectory);
        string full = LongPath.Combine(root, safeRelative);
        string resolved = Path.GetFullPath(full);
        string prefix = root.EndsWith('\\') ? root : root + "\\";
        if (!resolved.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || resolved.Length != full.Length)
            throw new UnsafePathException(safeRelative);
        return full;
    }

    private static bool Refuse(out string problem, string why)
    {
        problem = why;
        return false;
    }

    /// <summary>Complète les noms réservés (CON, NUL, COM1…) et ceux finissant par un point ou une espace.</summary>
    private static string MakeUsable(string name)
    {
        if (name[^1] is '.' or ' ')
            name = name.Length < MaxNameLength ? name + "_" : name[..^1] + "_";

        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        if (!IsDeviceName(stem)) return name;
        string rest = name[stem.Length..];
        string result = stem + "_" + rest;
        return result.Length <= MaxNameLength ? result : result[..MaxNameLength];
    }

    private static bool IsDeviceName(string stem)
    {
        if (stem.Length is < 3 or > 7) return false;
        string upper = stem.ToUpperInvariant();
        if (upper is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal))
               && upper[3] is (>= '0' and <= '9') or '¹' or '²' or '³';
    }
}

public sealed class UnsafePathException(string path) : Exception("Chemin refusé par sécurité : " + path);
