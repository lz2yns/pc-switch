using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
using PcSwitch.Core.IO;

namespace PcSwitch.Core.Steam;

/// <summary>Steam tel qu'il est installé sur un PC.</summary>
/// <param name="Libraries">Dossiers « steamapps », celui de Steam lui-même en premier.</param>
public sealed record SteamInstallation(string Folder, IReadOnlyList<string> Libraries)
{
    /// <summary>Captures d'écran et sauvegardes gardées par Steam, ou null.</summary>
    public string? UserData => Directory.Exists(LongPath.Extend(Path.Combine(Folder, "userdata"))) ? Path.Combine(Folder, "userdata") : null;
}

/// <summary>Un jeu installé : sa fiche, son dossier et ses ajouts du Workshop.</summary>
/// <param name="Library">Dossier « steamapps » qui le contient.</param>
/// <param name="Parts">Chemins dans ce dossier, à copier ensemble.</param>
public sealed record SteamGame(IReadOnlyList<int> AppIds, string Name, string Library, IReadOnlyList<string> Parts);

/// <summary>Steam sur ce PC. PC Switch lit ses fichiers et peut lui demander de se fermer, rien de plus.</summary>
public interface ISteam
{
    SteamInstallation? Find();
    bool IsRunning { get; }

    /// <summary>Demande à Steam de se fermer normalement, comme avec « Quitter ».</summary>
    void AskToClose();
}

/// <summary>Lecture des bibliothèques et des jeux.</summary>
public static class SteamFiles
{
    /// <summary>Composants communs que Steam réinstalle lui-même, présentés comme un jeu dans ses fichiers.</summary>
    private const int CommonRedistributables = 228980;

    private const long MaxFileSize = 4 * 1024 * 1024;

    /// <summary>Fiche d'un jeu, à la racine de sa bibliothèque : c'est elle qui dit à Steam qu'il est installé.</summary>
    public static bool IsManifest(string path) =>
        path.StartsWith("appmanifest_", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".acf", StringComparison.OrdinalIgnoreCase) && !path.Contains('\\');

    /// <summary>Lit une installation, ou rend null si ce dossier n'est pas celui de Steam.</summary>
    public static SteamInstallation? Open(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return null;
        string steam = LongPath.Normalize(folder.Replace('/', '\\'));
        string main = Path.Combine(steam, "steamapps");
        if (!Directory.Exists(LongPath.Extend(main))) return null;

        var libraries = new List<string> { main };
        foreach (string list in new[] { Path.Combine(main, "libraryfolders.vdf"), Path.Combine(steam, "config", "libraryfolders.vdf") })
        {
            if (ReadFile(list) is not { Children: [var all, ..] }) continue;
            foreach (var library in all.Children)
            {
                // Aujourd'hui « "1" { "path" "D:\…" } », autrefois « "1" "D:\…" ».
                if (!int.TryParse(library.Name, NumberStyles.None, CultureInfo.InvariantCulture, out _) || (library["path"]?.Value ?? library.Value) is not { } path || !Path.IsPathFullyQualified(path)) continue;
                string apps = Path.Combine(LongPath.Normalize(path), "steamapps");
                int known = libraries.FindIndex(l => l.Equals(apps, StringComparison.OrdinalIgnoreCase));
                // Windows donne le dossier de Steam en minuscules ; cette liste a la vraie orthographe.
                if (known >= 0) libraries[known] = apps;
                else if (Directory.Exists(LongPath.Extend(apps))) libraries.Add(apps);
            }
        }
        return new SteamInstallation(LongPath.Strip(Path.GetDirectoryName(libraries[0])!), libraries);
    }

    /// <summary>Jeux de toutes les bibliothèques, par ordre alphabétique.</summary>
    public static IReadOnlyList<SteamGame> ReadGames(SteamInstallation steam) =>
        [.. steam.Libraries.SelectMany(ReadLibrary).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>Numéros des jeux déjà connus de Steam sur ce PC.</summary>
    public static IReadOnlyList<int> ReadAppIds(SteamInstallation steam) => [.. steam.Libraries.SelectMany(Manifests).Select(m => m.AppId).Distinct()];

    private static IEnumerable<SteamGame> ReadLibrary(string library)
    {
        var games = new Dictionary<string, SteamGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, appId, app) in Manifests(library))
        {
            if (app["installdir"]?.Value is not { } folder || folder.Contains('\\') || !PathGuard.TryValidate(folder, out string safe, out _) || safe != folder) continue;
            if (!Directory.Exists(LongPath.Extend(Path.Combine(library, "common", folder)))) continue;
            string id = appId.ToString(CultureInfo.InvariantCulture);
            string name = app["name"]?.Value is { Length: > 0 } given ? given.Trim() : folder;
            string[] parts = [.. new[] { file, $@"common\{folder}", $@"workshop\appworkshop_{id}.acf", $@"workshop\content\{id}" }.Where(p => Path.Exists(LongPath.Extend(Path.Combine(library, p))))];
            // Deux jeux peuvent partager le même dossier (un jeu et ses épisodes) : ils se copient ensemble, une seule fois.
            games[folder] = games.TryGetValue(folder, out var other)
                ? other with { AppIds = [.. other.AppIds, appId], Name = other.Name + ", " + name, Parts = [.. other.Parts.Union(parts, StringComparer.OrdinalIgnoreCase)] }
                : new SteamGame([appId], name, library, parts);
        }
        return games.Values;
    }

    private static IEnumerable<(string File, int AppId, VdfNode App)> Manifests(string library)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(LongPath.Extend(library), "appmanifest_*.acf");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Bibliothèque Steam " + library, e);
            yield break;
        }
        foreach (string file in files.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (ReadFile(file)?["AppState"] is not { } app || !int.TryParse(app["appid"]?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int appId) || appId is <= 0 or CommonRedistributables) continue;
            yield return (Path.GetFileName(file), appId, app);
        }
    }

    private static VdfNode? ReadFile(string file)
    {
        try
        {
            // Steam peut être ouvert : on lit sans le gêner.
            using var stream = new FileStream(LongPath.Extend(file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxFileSize) return null;
            using var reader = new StreamReader(stream);
            return VdfNode.Parse(reader.ReadToEnd());
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            Log.Write("Fichier de Steam " + file, e);
            return null;
        }
    }
}

/// <summary>Le Steam de ce PC, trouvé là où il l'a lui-même noté.</summary>
public sealed class WindowsSteam : ISteam
{
    public SteamInstallation? Find()
    {
        // Le registre peut garder la trace d'un Steam désinstallé : le programme doit être là.
        foreach (string? folder in new[] { Read(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"), Read(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath") })
            if (folder is not null && File.Exists(Path.Combine(folder, "steam.exe")) && SteamFiles.Open(folder) is { } found) return found;
        return null;
    }

    private static string? Read(string key, string value)
    {
        try
        {
            return Registry.GetValue(key, value, null) as string;
        }
        catch (Exception e) when (e is IOException or System.Security.SecurityException)
        {
            Log.Write("Recherche de Steam", e);
            return null;
        }
    }

    public bool IsRunning
    {
        get
        {
            var running = Process.GetProcessesByName("steam");
            foreach (var process in running) process.Dispose();
            return running.Length > 0;
        }
    }

    public void AskToClose()
    {
        if (Find() is not { } steam || !IsRunning) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(steam.Folder, "steam.exe"), "-shutdown") { UseShellExecute = false });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Log.Write("Fermeture de Steam", e);
        }
    }
}

/// <summary>Un dossier qui imite Steam, pour les essais sur un seul PC : le vrai Steam n'est ni lu ni fermé.</summary>
public sealed class SteamInFolder(string folder) : ISteam
{
    private volatile bool _isRunning;

    public SteamInstallation? Find() => SteamFiles.Open(folder);

    public bool IsRunning
    {
        get => _isRunning;
        set => _isRunning = value;
    }

    public void AskToClose() => _isRunning = false;
}
