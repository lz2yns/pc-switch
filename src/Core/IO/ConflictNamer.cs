namespace PcSwitch.Core.IO;

/// <summary>
/// Noms donnés quand l'emplacement est déjà pris par un fichier différent :
/// « photo.jpg » devient « photo (ancien PC).jpg », puis « photo (ancien PC) (2).jpg », etc.
/// </summary>
public static class ConflictNamer
{
    public const string Suffix = " (ancien PC)";
    private const int MaxNameLength = 255;

    /// <param name="attempt">0 = nom d'origine, 1 = premier nom de secours, etc.</param>
    public static string ForFile(string name, int attempt)
    {
        if (attempt == 0) return name;
        int dot = name.LastIndexOf('.');
        // « .gitignore » n'a pas d'extension : tout est dans le nom.
        return dot <= 0 ? Build(name, "", attempt) : Build(name[..dot], name[dot..], attempt);
    }

    public static string ForDirectory(string name, int attempt) => attempt == 0 ? name : Build(name, "", attempt);

    private static string Build(string stem, string extension, int attempt)
    {
        string tail = attempt == 1 ? Suffix : $"{Suffix} ({attempt})";
        // Une « extension » démesurée n'en est pas une.
        if (extension.Length > 32)
        {
            stem += extension;
            extension = "";
        }
        int room = MaxNameLength - tail.Length - extension.Length;
        if (stem.Length > room)
        {
            stem = stem[..room];
            // Ne pas couper un emoji en deux.
            if (char.IsHighSurrogate(stem[^1])) stem = stem[..^1];
        }
        return stem + tail + extension;
    }
}
