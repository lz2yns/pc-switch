using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Scan;

namespace PcSwitch.Core.Extras;

/// <summary>Un favori, ou un dossier de favoris si <paramref name="Url"/> est null.</summary>
public sealed record Bookmark(string Title, string? Url, DateTime? Added, IReadOnlyList<Bookmark> Children)
{
    /// <summary>La barre affichée sous l'adresse, que les navigateurs savent remettre à sa place.</summary>
    public bool IsToolbar { get; init; }

    public int Count => Url is not null ? 1 : Children.Sum(c => c.Count);
}

/// <summary>Un profil de navigateur trouvé sur ce PC.</summary>
/// <param name="Profile">Nom donné au profil, ou null s'il n'y en a pas.</param>
/// <param name="Read">Lit les favoris, avec un dossier provisoire à disposition. Lève une exception si c'est impossible.</param>
public sealed record BrowserProfile(string Browser, string? Profile, Func<string, IReadOnlyList<Bookmark>> Read)
{
    /// <summary>Le navigateur a des favoris que lui seul peut lire : ceux qui sont lisibles peuvent être anciens.</summary>
    public bool HasLockedCopy { get; init; }
}

/// <param name="Browsers">Navigateurs dont les favoris ont été préparés.</param>
/// <param name="Unreadable">Ce qui n'a pas pu être lu, à signaler dans le rapport.</param>
public sealed record BookmarkExport(IReadOnlyList<string> Browsers, int Count, IReadOnlyList<UnreadablePart> Unreadable);

/// <summary>
/// Prépare les favoris des navigateurs dans des fichiers que tous savent importer. Les fichiers des navigateurs sont seulement lus.
/// Les mots de passe n'y sont pas : ils sont verrouillés par la session Windows.
/// </summary>
public static class Bookmarks
{
    private static readonly (KnownFolder Base, string Path, string Name)[] Chromium =
    [
        (KnownFolder.LocalAppData, @"Google\Chrome\User Data", "Chrome"),
        (KnownFolder.LocalAppData, @"Microsoft\Edge\User Data", "Edge"),
        (KnownFolder.LocalAppData, @"BraveSoftware\Brave-Browser\User Data", "Brave"),
        (KnownFolder.LocalAppData, @"Vivaldi\User Data", "Vivaldi"),
        (KnownFolder.LocalAppData, @"Chromium\User Data", "Chromium"),
        (KnownFolder.RoamingAppData, @"Opera Software\Opera Stable", "Opera"),
        (KnownFolder.RoamingAppData, @"Opera Software\Opera GX Stable", "Opera GX"),
    ];

    private static readonly (KnownFolder Base, string Path)[] Firefox =
    [
        (KnownFolder.RoamingAppData, @"Mozilla\Firefox"),
        (KnownFolder.LocalAppData, @"Packages\Mozilla.Firefox_n80bbvh6b1yt2\LocalCache\Roaming\Mozilla\Firefox"), // Version du Microsoft Store.
    ];

    public static IReadOnlyList<BrowserProfile> FindProfiles(IKnownFolders folders)
    {
        var found = new List<BrowserProfile>();
        foreach (var (root, path, name) in Chromium)
            if (folders.Find(root) is { } data) found.AddRange(ChromiumBookmarks.FindProfiles(Path.Combine(data, path), name));
        foreach (var (root, path) in Firefox)
            if (folders.Find(root) is { } data) found.AddRange(FirefoxBookmarks.FindProfiles(Path.Combine(data, path)));
        return found;
    }

    /// <summary>Écrit un fichier par profil dans <paramref name="target"/>, vidé au préalable. Les profils sans favori sont ignorés.</summary>
    /// <param name="work">Dossier provisoire, effacé ensuite.</param>
    public static BookmarkExport Export(IReadOnlyList<BrowserProfile> profiles, string target, string work, CancellationToken ct = default)
    {
        Recreate(target);
        var browsers = new List<string>();
        var unreadable = new List<UnreadablePart>();
        int count = 0;
        foreach (var profile in profiles)
        {
            ct.ThrowIfCancellationRequested();
            bool alone = profiles.Count(p => p.Browser == profile.Browser) == 1 || string.IsNullOrWhiteSpace(profile.Profile);
            string name = $"Favoris {(profile.Browser[0] is 'E' or 'O' ? "d'" : "de ")}{profile.Browser}" + (alone ? "" : $" ({profile.Profile!.Trim()})");
            if (profile.HasLockedCopy) unreadable.Add(new UnreadablePart(name, Reason.BrowserOnly));
            try
            {
                Recreate(work);
                var bookmarks = profile.Read(work);
                int total = bookmarks.Sum(b => b.Count);
                if (total == 0) continue;
                using (var file = new StreamWriter(NewFile(target, name), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false))) BookmarkFile.Write(file, name, bookmarks);
                count += total;
                if (!browsers.Contains(profile.Browser)) browsers.Add(profile.Browser);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or SqliteException or InvalidOperationException or FormatException)
            {
                Log.Write(name, e);
                unreadable.Add(new UnreadablePart(name, IoErrors.ReadReason(IoErrors.CodeOf(e))));
            }
            finally
            {
                Clear(work);
            }
        }
        return new BookmarkExport(browsers, count, unreadable);
    }

    private static FileStream NewFile(string folder, string name)
    {
        // Le nom du profil est libre : « Marie / travail » ne peut pas servir tel quel.
        string wanted = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c));
        if (!PathGuard.TryValidate(wanted, out string safe, out _)) safe = "Favoris";
        for (int i = 1; ; i++)
        {
            string path = Path.Combine(folder, safe + (i == 1 ? "" : $" ({i})") + ".html");
            if (!File.Exists(path)) return new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        }
    }

    private static void Recreate(string folder)
    {
        Clear(folder);
        Directory.CreateDirectory(folder);
    }

    private static void Clear(string folder)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}

/// <summary>Chrome, Edge et leurs cousins : un fichier JSON par profil.</summary>
public static class ChromiumBookmarks
{
    private const int MaxDepth = 100;

    /// <summary>Favoris gardés sur ce PC, puis ceux du compte connecté : les versions récentes ont deux fichiers.</summary>
    private static readonly string[] Files = ["Bookmarks", "AccountBookmarks"];

    /// <summary>Les versions récentes gardent aussi une copie chiffrée de chacun. Aujourd'hui les deux ont le même contenu ; si la copie lisible n'est plus tenue à jour, il faut le dire.</summary>
    private static readonly string[] Locked = ["EncryptedBookmarks2", "EncryptedAccountBookmarks2"];

    /// <summary>Le chiffrement ajoute toujours ces octets : à taille égale, le contenu est le même.</summary>
    private const int EncryptionOverhead = 31;

    private static readonly HashSet<string> NotPersonal = new(StringComparer.OrdinalIgnoreCase) { "Guest Profile", "System Profile" };

    public static IEnumerable<BrowserProfile> FindProfiles(string userData, string browser)
    {
        if (!Directory.Exists(userData)) yield break;
        var names = ReadNames(Path.Combine(userData, "Local State"));
        // Le dossier lui-même est un profil dans les anciennes versions d'Opera.
        foreach (string folder in new[] { userData }.Concat(Directory.GetDirectories(userData).Order(StringComparer.OrdinalIgnoreCase)))
        {
            string name = Path.GetFileName(folder);
            if (NotPersonal.Contains(name)) continue;
            string[] files = [.. Files.Select(f => Path.Combine(folder, f)).Where(File.Exists)];
            bool locked = Files.Zip(Locked).Any(pair => IsOutdated(Path.Combine(folder, pair.First), Path.Combine(folder, pair.Second)));
            if (files.Length > 0 || locked) yield return new BrowserProfile(browser, names.GetValueOrDefault(name), _ => ReadAll(files)) { HasLockedCopy = locked };
        }
    }

    /// <summary>Vrai si la copie chiffrée contient autre chose que la copie lisible, et de plus récent.</summary>
    private static bool IsOutdated(string readable, string encrypted)
    {
        var (plain, locked) = (new FileInfo(readable), new FileInfo(encrypted));
        return locked.Exists && (!plain.Exists || (locked.LastWriteTimeUtc > plain.LastWriteTimeUtc.AddMinutes(1) && locked.Length != plain.Length + EncryptionOverhead));
    }

    private static Dictionary<string, string> ReadNames(string localState)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(localState)) return names;
            using var stream = OpenShared(localState);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.TryGetProperty("profile", out var profile) && profile.TryGetProperty("info_cache", out var cache) && cache.ValueKind == JsonValueKind.Object)
                foreach (var entry in cache.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String) names[entry.Name] = name.GetString()!;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Log.Write("Noms des profils", e);
        }
        return names;
    }

    private static IReadOnlyList<Bookmark> ReadAll(string[] files)
    {
        IReadOnlyList<Bookmark> all = [];
        foreach (string file in files)
        {
            using var stream = OpenShared(file);
            all = Merge(all, Read(stream));
        }
        return all;
    }

    private static FileStream OpenShared(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public static IReadOnlyList<Bookmark> Read(Stream json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxDepth * 3 });
        if (!document.RootElement.TryGetProperty("roots", out var roots) || roots.ValueKind != JsonValueKind.Object) return [];
        var found = new List<Bookmark>();
        foreach (var root in roots.EnumerateObject())
        {
            if (root.Value.ValueKind != JsonValueKind.Object || ReadNode(root.Value, 0) is not { Url: null } folder || folder.Count == 0) continue;
            found.Add(root.Name switch
            {
                "bookmark_bar" => folder with { Title = "Barre de favoris", IsToolbar = true },
                "other" => folder with { Title = "Autres favoris" },
                "synced" => folder with { Title = "Favoris du téléphone" },
                _ => folder,
            });
        }
        return found;
    }

    private static Bookmark? ReadNode(JsonElement node, int depth)
    {
        if (depth > MaxDepth || node.ValueKind != JsonValueKind.Object) return null;
        string title = Text(node, "name") ?? "";
        if (Text(node, "type") == "url") return Text(node, "url") is { Length: > 0 } url ? new Bookmark(title, url, Date(Text(node, "date_added")), []) : null;
        if (!node.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array) return new Bookmark(title, null, null, []);
        return new Bookmark(title, null, Date(Text(node, "date_added")), [.. children.EnumerateArray().Select(c => ReadNode(c, depth + 1)).OfType<Bookmark>()]);
    }

    private static string? Text(JsonElement node, string name) => node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Microsecondes depuis 1601.</summary>
    private static DateTime? Date(string? text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long us) && us is > 0 and < 100_000_000_000_000_000 ? DateTime.FromFileTimeUtc(us * 10) : null;

    /// <summary>Réunit deux listes sans répéter ce qui est dans les deux.</summary>
    public static IReadOnlyList<Bookmark> Merge(IReadOnlyList<Bookmark> first, IReadOnlyList<Bookmark> second)
    {
        var all = first.ToList();
        foreach (var item in second)
        {
            int same = all.FindIndex(b => b.Title == item.Title && b.Url == item.Url);
            if (same < 0) all.Add(item);
            else if (item.Url is null) all[same] = all[same] with { Children = Merge(all[same].Children, item.Children) };
        }
        return all;
    }
}

/// <summary>Firefox : une base de données par profil, copiée avant d'être lue pour ne pas déranger le navigateur.</summary>
public static class FirefoxBookmarks
{
    private const string Database = "places.sqlite";
    private const int CopyAttempts = 4;

    public static IEnumerable<BrowserProfile> FindProfiles(string root)
    {
        string list = Path.Combine(root, "profiles.ini");
        if (!File.Exists(list)) yield break;
        string? name = null, path = null;
        bool relative = true;
        // Une section vide à la fin fait traiter la dernière comme les autres.
        foreach (string line in File.ReadAllLines(list).Append("["))
        {
            string text = line.Trim();
            if (text.StartsWith('['))
            {
                if (path is not null)
                {
                    string folder = relative ? Path.Combine(root, path.Replace('/', '\\')) : path;
                    if (File.Exists(Path.Combine(folder, Database))) yield return new BrowserProfile("Firefox", name, work => ReadCopy(folder, work));
                }
                (name, path, relative) = (null, null, true);
            }
            else if (text.StartsWith("Name=", StringComparison.OrdinalIgnoreCase)) name = text[5..];
            else if (text.StartsWith("Path=", StringComparison.OrdinalIgnoreCase)) path = text[5..];
            else if (text.StartsWith("IsRelative=", StringComparison.OrdinalIgnoreCase)) relative = text[11..] != "0";
        }
    }

    private static IReadOnlyList<Bookmark> ReadCopy(string profile, string work)
    {
        string copy = Path.Combine(work, Database);
        CopyConsistently(profile, copy);
        return Read(copy);
    }

    /// <summary>La base et ses dernières modifications sont dans deux fichiers : si l'un change pendant la copie, on recommence.</summary>
    private static void CopyConsistently(string profile, string copy)
    {
        for (int attempt = 1; ; attempt++)
        {
            var before = Stamp();
            Copy("");
            Copy("-wal");
            if (Stamp() == before) return;
            if (attempt == CopyAttempts) throw new IOException("Les favoris changent sans arrêt.");
            Thread.Sleep(300);
        }

        (long, DateTime, long, DateTime) Stamp()
        {
            var data = new FileInfo(Path.Combine(profile, Database));
            var changes = new FileInfo(Path.Combine(profile, Database + "-wal"));
            return (data.Length, data.LastWriteTimeUtc, changes.Exists ? changes.Length : 0, changes.Exists ? changes.LastWriteTimeUtc : default);
        }

        void Copy(string suffix)
        {
            string from = Path.Combine(profile, Database + suffix);
            File.Delete(copy + suffix);
            if (!File.Exists(from)) return;
            using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var target = new FileStream(copy + suffix, FileMode.CreateNew, FileAccess.Write);
            source.CopyTo(target);
        }
    }

    /// <summary>Lit une copie de « places.sqlite ».</summary>
    public static IReadOnlyList<Bookmark> Read(string file)
    {
        const int isUrl = 1, isFolder = 2;
        var rows = new List<(long Id, long Parent, int Type, string Title, string? Url, DateTime? Added, string Guid)>();
        using (var connection = Journal.Database.Open(file))
        using (var query = new Statement(connection, "SELECT b.id,b.parent,b.type,IFNULL(b.title,''),p.url,b.dateAdded,IFNULL(b.guid,'') FROM moz_bookmarks b LEFT JOIN moz_places p ON p.id=b.fk ORDER BY b.parent,b.position"))
        using (var reader = query.Read())
        {
            while (reader.Read())
            {
                DateTime? added = reader.IsDBNull(5) || reader.GetInt64(5) is <= 0 or > 100_000_000_000_000_000 ? null : DateTime.UnixEpoch.AddTicks(reader.GetInt64(5) * 10);
                rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? 0 : reader.GetInt64(1), reader.GetInt32(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), added, reader.GetString(6)));
            }
        }
        var children = rows.ToLookup(r => r.Parent);
        var seen = new HashSet<long>();
        return [.. rows.Where(r => r.Guid == "root________").SelectMany(r => children[r.Id]).Select(Convert).OfType<Bookmark>().Where(b => b.Count > 0)];

        Bookmark? Convert((long Id, long Parent, int Type, string Title, string? Url, DateTime? Added, string Guid) row)
        {
            // Les étiquettes répètent des favoris déjà présents ailleurs ; « place: » désigne une recherche interne à Firefox.
            if (row.Guid == "tags________" || !seen.Add(row.Id)) return null;
            if (row.Type == isUrl) return row.Url is { Length: > 0 } url && !url.StartsWith("place:", StringComparison.OrdinalIgnoreCase) ? new Bookmark(row.Title, url, row.Added, []) : null;
            if (row.Type != isFolder) return null;
            string title = row.Guid switch
            {
                "toolbar_____" => "Barre personnelle",
                "menu________" => "Menu des marque-pages",
                "unfiled_____" => "Autres marque-pages",
                "mobile______" => "Marque-pages du téléphone",
                _ => row.Title,
            };
            return new Bookmark(title, null, row.Added, [.. children[row.Id].Select(Convert).OfType<Bookmark>()]) { IsToolbar = row.Guid == "toolbar_____" };
        }
    }
}

/// <summary>Fichier de favoris au format que tous les navigateurs savent importer.</summary>
public static class BookmarkFile
{
    public static void Write(TextWriter w, string title, IReadOnlyList<Bookmark> bookmarks)
    {
        w.Write("<!DOCTYPE NETSCAPE-Bookmark-file-1>\n<!-- Fichier de favoris, à importer depuis votre navigateur. -->\n<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">\n");
        w.Write($"<TITLE>{WebUtility.HtmlEncode(title)}</TITLE>\n<H1>{WebUtility.HtmlEncode(title)}</H1>\n<DL><p>\n");
        foreach (var bookmark in bookmarks) Write(w, bookmark, 1);
        w.Write("</DL><p>\n");
    }

    private static void Write(TextWriter w, Bookmark bookmark, int depth)
    {
        string indent = new(' ', Math.Min(depth, 20) * 4);
        string date = bookmark.Added is { } added ? $" ADD_DATE=\"{((DateTimeOffset)added).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}\"" : "";
        if (bookmark.Url is { } url)
        {
            w.Write($"{indent}<DT><A HREF=\"{WebUtility.HtmlEncode(url)}\"{date}>{WebUtility.HtmlEncode(bookmark.Title)}</A>\n");
            return;
        }
        w.Write($"{indent}<DT><H3{date}{(bookmark.IsToolbar ? " PERSONAL_TOOLBAR_FOLDER=\"true\"" : "")}>{WebUtility.HtmlEncode(bookmark.Title)}</H3>\n{indent}<DL><p>\n");
        foreach (var child in bookmark.Children) Write(w, child, depth + 1);
        w.Write($"{indent}</DL><p>\n");
    }
}
