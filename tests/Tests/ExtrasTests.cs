using Microsoft.Data.Sqlite;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Extras;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Report;
using PcSwitch.Core.Scan;
using PcSwitch.Core.Software;
using PcSwitch.Core.Steam;

namespace PcSwitch.Tests;

/// <summary>Un faux Steam, écrit comme le vrai.</summary>
public static class FakeSteam
{
    public static string Game(string library, int id, string name, string folder, params string[] files)
    {
        Directory.CreateDirectory(Path.Combine(library, "common"));
        File.WriteAllText(Path.Combine(library, $"appmanifest_{id}.acf"), $"\"AppState\"\r\n{{\r\n\t\"appid\"\t\t\"{id}\"\r\n\t\"name\"\t\t\"{name}\"\r\n\t\"StateFlags\"\t\t\"4\"\r\n\t\"installdir\"\t\t\"{folder}\"\r\n\t\"InstalledDepots\"\r\n\t{{\r\n\t\t\"{id + 1}\"\r\n\t\t{{\r\n\t\t\t\"size\"\t\t\"1\"\r\n\t\t}}\r\n\t}}\r\n}}\r\n");
        foreach (string file in files) TestArea.Write(library, Path.Combine("common", folder, file), name + file);
        return library;
    }

    public static void Libraries(string steam, params string[] libraries) =>
        File.WriteAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"), "\"libraryfolders\"\n{\n" + string.Concat(libraries.Select((l, i) => $"\t\"{i}\"\n\t{{\n\t\t\"path\"\t\t\"{l.Replace("\\", "\\\\")}\"\n\t\t\"apps\"\n\t\t{{\n\t\t}}\n\t}}\n")) + "}\n");
}

public class SteamTests : IDisposable
{
    private readonly TestArea _area = new();
    private readonly string _steam, _main, _second;

    public SteamTests()
    {
        _steam = _area.Folder("Steam");
        _main = Path.Combine(_steam, "steamapps");
        _second = Path.Combine(_area.Folder("Jeux"), "steamapps");
        Directory.CreateDirectory(_main);
        Directory.CreateDirectory(_second);
        FakeSteam.Libraries(_steam, _steam, Path.GetDirectoryName(_second)!, _area.Root + @"\disparu");
    }

    [Fact]
    public void Lecture_du_format_de_Steam()
    {
        var root = VdfNode.Parse("\uFEFF// commentaire\n\"A\" { \"chemin\" \"C:\\\\Jeux \\\"x\\\"\" nu valeur [$WIN32] \"b\"{} }");
        Assert.Equal("C:\\Jeux \"x\"", root["a"]!["CHEMIN"]!.Value);
        Assert.Equal("valeur", root["A"]!["nu"]!.Value);
        Assert.Empty(root["A"]!["b"]!.Children);
        Assert.Null(root["absent"]);
        foreach (string broken in new[] { "\"a\"", "\"a\" {", "}", "\"a\" }", "{", "\"a\" \"b", string.Concat(Enumerable.Repeat("\"a\"{", 200)) })
            Assert.Throws<FormatException>(() => VdfNode.Parse(broken));
    }

    [Fact]
    public void Trouve_les_bibliotheques_et_les_jeux()
    {
        FakeSteam.Game(_main, 10, "Zeste", "Zeste", "jeu.exe");
        FakeSteam.Game(_second, 20, "Aventure : le retour", "Aventure", @"data\niveau.pak");
        TestArea.Write(_second, @"workshop\content\20\1\objet.bin", "x");
        TestArea.Write(_second, "workshop\\appworkshop_20.acf", "x");
        FakeSteam.Game(_second, 228980, "Steamworks Common Redistributables", "Steamworks Shared", "a.exe");
        FakeSteam.Game(_second, 30, "Désinstallé", "Absent"); // Fiche sans dossier.
        TestArea.Write(Path.GetDirectoryName(_second)!, @"marie\secret.txt", "x");
        FakeSteam.Game(_second, 40, "Piège", @"..\\..\\marie"); // Désigne un dossier bien réel, hors de la bibliothèque.
        File.WriteAllText(Path.Combine(_second, "appmanifest_50.acf"), "abîmé {");
        FakeSteam.Game(_second, 60, "Épisode deux", "Aventure");

        var steam = SteamFiles.Open(_steam.ToLowerInvariant().Replace('\\', '/'))!;
        Assert.Equal([_main, _second], steam.Libraries); // Avec la vraie orthographe.
        Assert.Equal(_steam, steam.Folder);
        Assert.Null(steam.UserData);

        var games = SteamFiles.ReadGames(steam);
        Assert.Equal(["Aventure : le retour, Épisode deux", "Zeste"], games.Select(g => g.Name));
        Assert.Equal([20, 60], games[0].AppIds);
        Assert.Equal(["appmanifest_20.acf", @"common\Aventure", @"workshop\appworkshop_20.acf", @"workshop\content\20", "appmanifest_60.acf"], games[0].Parts);
        Assert.Equal([10, 20, 30, 40, 60], SteamFiles.ReadAppIds(steam).Order());

        Assert.Null(SteamFiles.Open(_area.Folder("autre")));
        Assert.Null(SteamFiles.Open("relatif"));
        Assert.Null(SteamFiles.Open(null));
    }

    [Fact]
    public void Range_les_jeux_dans_une_bibliotheque_de_Steam()
    {
        var folders = new FolderSetUnder(_area.Folder("paul"));
        var taken = new HashSet<string>();
        var planner = new DestinationPlanner(folders) { SteamLibraries = () => [@"C:\Steam\steamapps", @"D:\Jeux\steamapps"] };
        string Place(string? drive) => planner.Place(RootKind.SteamGame, "Jeu", "", drive, taken).Path;
        Assert.Equal(@"C:\Steam\steamapps", LongPath.Strip(Place(null)));
        Assert.Equal(@"C:\Steam\steamapps", LongPath.Strip(Place(null))); // Deux jeux partagent la bibliothèque.
        Assert.Equal(@"D:\Jeux\steamapps", LongPath.Strip(Place(@"D:\")));
        Assert.Equal(@"E:\SteamLibrary\steamapps", LongPath.Strip(Place(@"E:\")));
        Assert.Equal(@"C:\", planner.DefaultDrive(RootKind.SteamGame).DriveRoot);
        Assert.EndsWith(@"SteamLibrary\steamapps", new DestinationPlanner(folders).Place(RootKind.SteamGame, "Jeu", "", null, taken).Path);
        Assert.EndsWith(@"Ancien PC\Favoris des navigateurs", planner.Place(RootKind.Bookmarks, @"..\..\x", "", null, taken).Path);
        Assert.EndsWith(@"Ancien PC\Captures et sauvegardes Steam", planner.Place(RootKind.SteamData, "x", @"C:\Steam\userdata", null, taken).Path);
    }

    /// <summary>Un disque avec une bibliothèque Steam dessus : chaque fichier est copié une fois, ou expliqué, jamais les deux.</summary>
    [Fact]
    public void Rien_n_est_copie_deux_fois_ni_oublie()
    {
        string profile = _area.Folder("marie");
        foreach (string name in new[] { "Desktop", "Documents" }) Directory.CreateDirectory(Path.Combine(profile, name));
        TestArea.Write(profile, "seul.txt", "x");
        TestArea.Write(profile, @"Documents\a.txt", "x");
        FakeSteam.Game(_second, 20, "Aventure", "Aventure", "jeu.exe", @"data\niveau.pak");
        FakeSteam.Game(_second, 70, "Autre", "Autre", "jeu.exe");
        TestArea.Write(_second, @"common\Reste d'un jeu\sauvegarde.dat", "x");
        TestArea.Write(_second, @"downloading\20\x.bin", "x");
        TestArea.Write(_second, @"shadercache\20\x.bin", "x");
        TestArea.Write(Path.GetDirectoryName(_second)!, @"temp\garde.txt", "x"); // « temp » ailleurs que dans steamapps : copié.
        TestArea.Write(_steam, @"userdata\1\760\remote\20\screenshots\photo.jpg", "x");

        var rules = new ExclusionRules(new SystemLocations());
        var catalog = new SourceCatalog(new FolderSetUnder(profile), rules, () => [new LocalDrive(Path.GetDirectoryName(_second)!, "", 1, 1)]) { IsExternal = _ => false, Steam = SteamFiles.Open(_steam) };
        var found = catalog.Find().ToList();
        Assert.Equal(["Aventure", "Autre", "Captures et sauvegardes Steam"], found.Where(p => p.Kind is RootKind.SteamGame or RootKind.SteamData).Select(p => p.Label).OrderByDescending(l => l.StartsWith("Av")).ThenBy(l => l));
        // Le dossier personnel entier, ajouté à la main : il ne reprend rien de ce qui est déjà proposé.
        found.Add(catalog.Choose(profile).Proposal!);
        Assert.Equal(Reason.CoveredElsewhere, catalog.Choose(Path.Combine(_second, "common", "Aventure")).Refusal);

        using var manifest = SourceManifest.Create(Path.Combine(_area.Root, "liste.db"));
        using var analysis = new SourceAnalysis(manifest, rules);
        int done = 0;
        analysis.Progressed += (_, _, finished) => { if (finished) Interlocked.Increment(ref done); };
        analysis.Add([.. found]);
        for (int i = 0; i < 1000 && done < found.Count; i++) Thread.Sleep(10);
        analysis.Suspend();

        var unticked = found.Single(p => p.Label == "Autre");
        analysis.Select(found.Select(p => p.Id).Where(id => id != unticked.Id).ToHashSet());
        var bases = manifest.Roots.ToDictionary(r => r.Id, r => r.BasePath);
        string[] files = [.. manifest.SelectedFilesAfter(0, 1000).Select(f => Path.Combine(bases[f.RootId], f.Path))];
        Assert.Equal(files.Length, files.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var skipped = manifest.SelectedSkippedAfter(0, 1000).ToLookup(s => Path.Combine(bases[s.RootId], s.Path), s => s.Reason, StringComparer.OrdinalIgnoreCase);
        foreach (string tree in new[] { profile, Path.GetDirectoryName(_second)!, Path.Combine(_steam, "userdata") })
            foreach (string file in Directory.GetFiles(tree, "*", SearchOption.AllDirectories))
                Assert.True(files.Contains(file) || Parents(file).Any(p => skipped[p].Any(r => r != Reason.CoveredElsewhere)), "Ni copié ni expliqué : " + file);
        Assert.Equal([Reason.NotChosen], skipped[Path.Combine(_second, "common", "Autre")]);
        Assert.Equal([Reason.NotChosen], skipped[Path.Combine(_second, "appmanifest_70.acf")]);
        Assert.Equal([Reason.CoveredElsewhere], skipped[Path.Combine(_second, "common", "Aventure")]);
        Assert.Equal([Reason.Temporary], skipped[Path.Combine(_second, "downloading")]);
        Assert.Equal([Reason.Cache], skipped[Path.Combine(_second, "shadercache")]);
        Assert.Contains(Path.Combine(Path.GetDirectoryName(_second)!, "temp", "garde.txt"), files);

        static IEnumerable<string> Parents(string path)
        {
            for (string? p = path; p is not null; p = Path.GetDirectoryName(p)) yield return p;
        }
    }

    public void Dispose() => _area.Dispose();
}

public class ExtrasTests : IDisposable
{
    private readonly TestArea _area = new();
    private readonly string _profile, _work;
    private readonly FolderSetUnder _folders;

    public ExtrasTests()
    {
        _profile = _area.Folder("marie");
        _work = _area.Folder("travail");
        Directory.CreateDirectory(Path.Combine(_profile, @"AppData\Local"));
        Directory.CreateDirectory(Path.Combine(_profile, @"AppData\Roaming"));
        _folders = new FolderSetUnder(_profile);
    }

    private sealed class NoSoftware(params SoftwareEntry[] entries) : ISoftwareLister
    {
        public Task<SoftwareList> ListAsync(CancellationToken ct) => Task.FromResult(new SoftwareList(entries, true));
    }

    private const string ChromeJson = """
        { "checksum": "x", "roots": {
            "bookmark_bar": { "children": [
                { "date_added": "13350000000000000", "name": "Journal <été>", "type": "url", "url": "https://journal.example/?a=1&b=2" },
                { "name": "Recettes", "type": "folder", "children": [ { "name": "Tarte", "type": "url", "url": "https://tarte.example/" } ] } ], "name": "Bookmarks bar", "type": "folder" },
            "other": { "children": [], "name": "Other", "type": "folder" },
            "synced": { "children": [ { "name": "Bus", "type": "url", "url": "https://bus.example/" } ], "name": "Mobile", "type": "folder" },
            "version_inconnue": 12 }, "version": 1 }
        """;

    private const string AccountJson = """
        { "roots": { "bookmark_bar": { "children": [
            { "name": "Recettes", "type": "folder", "children": [ { "name": "Tarte", "type": "url", "url": "https://tarte.example/" }, { "name": "Soupe", "type": "url", "url": "https://soupe.example/" } ] } ], "type": "folder" } } }
        """;

    private void WriteChrome()
    {
        const string data = @"AppData\Local\Google\Chrome\User Data";
        TestArea.Write(_profile, data + @"\Default\Bookmarks", ChromeJson);
        TestArea.Write(_profile, data + @"\Default\AccountBookmarks", AccountJson);
        TestArea.Write(_profile, data + @"\Profile 1\Bookmarks", AccountJson);
        TestArea.Write(_profile, data + @"\System Profile\Bookmarks", ChromeJson);
        TestArea.Write(_profile, data + @"\Local State", """{ "profile": { "info_cache": { "Default": { "name": "Marie" }, "Profile 1": { "name": "Marie / travail" } } } }""");
    }

    private void WriteFirefox(string folder = "abc.default-release")
    {
        string root = Path.Combine(_profile, @"AppData\Roaming\Mozilla\Firefox");
        TestArea.Write(root, "profiles.ini", $"[Install1]\nDefault=Profiles/{folder}\n\n[Profile0]\nName=default\nIsRelative=1\nPath=Profiles/{folder}\nDefault=1\n");
        Directory.CreateDirectory(Path.Combine(root, "Profiles", folder));
        using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "Profiles", folder, "places.sqlite")};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE moz_places(id INTEGER PRIMARY KEY, url TEXT);
            CREATE TABLE moz_bookmarks(id INTEGER PRIMARY KEY, type INTEGER, fk INTEGER, parent INTEGER, position INTEGER, title TEXT, dateAdded INTEGER, guid TEXT);
            INSERT INTO moz_places VALUES(1,'https://jardin.example/'),(2,'place:sort=8'),(3,'https://chat.example/'),(4,'https://chien.example/');
            INSERT INTO moz_bookmarks VALUES(1,2,NULL,0,0,'','0','root________'),(2,2,NULL,1,0,'menu',0,'menu________'),(3,2,NULL,1,1,'toolbar',0,'toolbar_____'),(4,2,NULL,1,2,'tags',0,'tags________'),
                (5,1,3,3,1,'Chat',1700000000000000,'aaa'),(6,1,1,3,0,'Jardin',1700000000000000,'bbb'),(7,1,2,3,2,'Recherche',0,'ccc'),(8,2,NULL,2,0,'Dossier',0,'ddd'),(9,1,4,8,0,NULL,0,'eee'),
                (10,2,NULL,4,0,'étiquette',0,'fff'),(11,1,1,10,0,NULL,0,'ggg'),(12,3,NULL,2,1,'',0,'hhh');
            """;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void Favoris_de_tous_les_navigateurs()
    {
        WriteChrome();
        WriteFirefox();
        string target = Path.Combine(_work, "Favoris");
        var before = Snapshot(_profile);
        var export = Bookmarks.Export(Bookmarks.FindProfiles(_folders), target, target + ".lecture");

        Assert.Equal(["Chrome", "Firefox"], export.Browsers);
        Assert.Empty(export.Unreadable);
        Assert.Equal(["Favoris de Chrome (Marie - travail).html", "Favoris de Chrome (Marie).html", "Favoris de Firefox.html"], Directory.GetFiles(target).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(4 + 2 + 3, export.Count);
        Assert.False(Directory.Exists(target + ".lecture"));
        Assert.Equal(before, Snapshot(_profile)); // Les fichiers des navigateurs n'ont pas bougé.

        string chrome = File.ReadAllText(Path.Combine(target, "Favoris de Chrome (Marie).html"));
        Assert.StartsWith("<!DOCTYPE NETSCAPE-Bookmark-file-1>", chrome);
        Assert.Contains("PERSONAL_TOOLBAR_FOLDER=\"true\">Barre de favoris</H3>", chrome);
        Assert.Contains("<A HREF=\"https://journal.example/?a=1&amp;b=2\" ADD_DATE=\"1705526400\">Journal &lt;&#233;t&#233;&gt;</A>", chrome);
        Assert.Single(chrome.Split("tarte.example").Skip(1)); // Présent dans les deux fichiers, écrit une fois.
        Assert.Contains("Favoris du t&#233;l&#233;phone", chrome);
        Assert.DoesNotContain("Autres favoris", chrome); // Dossier vide.
        Assert.Equal(chrome.Split("<DL><p>").Length, chrome.Split("</DL><p>").Length);

        string firefox = File.ReadAllText(Path.Combine(target, "Favoris de Firefox.html"));
        Assert.True(firefox.IndexOf("Jardin", StringComparison.Ordinal) < firefox.IndexOf("Chat", StringComparison.Ordinal)); // Dans l'ordre de la barre.
        Assert.Contains("ADD_DATE=\"1700000000\"", firefox);
        Assert.Contains("chien.example", firefox);
        Assert.DoesNotContain("place:", firefox);
        Assert.DoesNotContain("tiquette", firefox);
    }

    [Fact]
    public void Firefox_ouvert_ses_dernieres_modifications_sont_lues()
    {
        WriteFirefox();
        string file = Path.Combine(_profile, @"AppData\Roaming\Mozilla\Firefox\Profiles\abc.default-release\places.sqlite");
        using var open = new SqliteConnection($"Data Source={file};Pooling=False");
        open.Open();
        using var command = open.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; INSERT INTO moz_places VALUES(9,'https://recent.example/'); INSERT INTO moz_bookmarks VALUES(20,1,9,3,9,'Récent',0,'zzz');";
        command.ExecuteNonQuery();
        Assert.True(new FileInfo(file + "-wal").Length > 0);
        var export = Bookmarks.Export(Bookmarks.FindProfiles(_folders), Path.Combine(_work, "F"), Path.Combine(_work, "L"));
        Assert.Contains("recent.example", File.ReadAllText(Path.Combine(_work, "F", "Favoris de Firefox.html")));
        Assert.Equal(4, export.Count);
    }

    [Fact]
    public async Task Favoris_illisibles_signales_puis_retentes()
    {
        WriteChrome();
        const string edge = @"AppData\Local\Microsoft\Edge\User Data\Default\";
        TestArea.Write(_profile, edge + "EncryptedBookmarks2", new string('x', 500));
        var builder = new ExtrasBuilder(_work, _folders, new WallpaperInFolder(_profile), new NoSoftware());
        var proposal = builder.Announce().Single(p => p.Kind == RootKind.Bookmarks) with { Id = 7 };
        PreparedExtra? locked;
        using (new FileStream(Path.Combine(_profile, @"AppData\Local\Google\Chrome\User Data\Default\Bookmarks"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            locked = await builder.PrepareAsync(proposal, default);
        Assert.True(locked!.IsWorthRetrying);
        Assert.Equal([new UnreadablePart("Favoris de Chrome (Marie)", Reason.Locked), new UnreadablePart("Favoris d'Edge", Reason.BrowserOnly)], locked.Proposal.Unreadable);
        Assert.Equal("2\u00A0favoris", locked.Proposal.Summary);

        var ready = await builder.PrepareAsync(proposal, default);
        Assert.False(ready!.IsWorthRetrying);
        Assert.Equal([new UnreadablePart("Favoris d'Edge", Reason.BrowserOnly)], ready.Proposal.Unreadable);

        // Même contenu dans les deux copies (31 octets de plus une fois chiffré) : rien à signaler.
        TestArea.Write(_profile, edge + "Bookmarks", AccountJson);
        byte[] same = new byte[new FileInfo(Path.Combine(_profile, edge + "Bookmarks")).Length + 31];
        File.WriteAllBytes(Path.Combine(_profile, edge + "EncryptedBookmarks2"), same);
        File.SetLastWriteTimeUtc(Path.Combine(_profile, edge + "EncryptedBookmarks2"), DateTime.UtcNow.AddDays(1));
        Assert.Empty((await builder.PrepareAsync(proposal, default))!.Proposal.Unreadable);
        File.WriteAllBytes(Path.Combine(_profile, edge + "EncryptedBookmarks2"), [.. same, 1]);
        File.SetLastWriteTimeUtc(Path.Combine(_profile, edge + "EncryptedBookmarks2"), DateTime.UtcNow.AddDays(1));
        Assert.Equal(Reason.BrowserOnly, Assert.Single((await builder.PrepareAsync(proposal, default))!.Proposal.Unreadable).Reason);

        // Ce qui n'a pas pu être lu figure dans la liste envoyée, donc dans le rapport.
        using var manifest = SourceManifest.Create(Path.Combine(_work, "liste.db"));
        using var analysis = new SourceAnalysis(manifest, new ExclusionRules(new SystemLocations(), [_work]));
        ScanTotals? totals = null;
        analysis.Progressed += (_, t, done) => { if (done) totals = t; };
        analysis.Add(locked.Proposal);
        for (int i = 0; i < 500 && totals is null; i++) Thread.Sleep(10);
        Assert.Equal(2, totals!.Unreadable);
        analysis.Suspend();
        analysis.Select(new HashSet<int> { 7 });
        Assert.Equal([("Favoris de Chrome (Marie)", Reason.Locked), ("Favoris d'Edge", Reason.BrowserOnly)], manifest.SelectedSkippedAfter(0, 9).Select(s => (s.Path, s.Reason)));
    }

    [Fact]
    public async Task Rien_a_preparer_rien_de_propose()
    {
        var builder = new ExtrasBuilder(_work, _folders, new WallpaperInFolder(_profile), new NoSoftware());
        foreach (var proposal in builder.Announce()) Assert.Null(await builder.PrepareAsync(proposal, default));
    }

    [Theory]
    [InlineData("89504E470D0A1A0A", ".png")]
    [InlineData("FFD8FFE000104A46", ".jpg")]
    [InlineData("424D000000000000", ".bmp")]
    [InlineData("524946460000000057454250", ".webp")]
    [InlineData("00000018667479706865696300000000", ".heic")]
    [InlineData("4D5A900003000000", null)] // Un programme n'est pas une image.
    [InlineData("", null)]
    public void Fond_d_ecran_selon_son_vrai_contenu(string start, string? extension)
    {
        string image = Path.Combine(_area.Root, "TranscodedWallpaper");
        File.WriteAllBytes(image, Convert.FromHexString(start));
        string target = Path.Combine(_work, "Fond");
        Assert.Equal(extension is not null, WallpaperFile.Save(image, target));
        if (extension is not null) Assert.Equal(["Fond d'écran" + extension], Directory.GetFiles(target).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Fond_et_liste_des_logiciels_deviennent_des_fichiers()
    {
        File.WriteAllBytes(Path.Combine(_profile, "fond.png"), Convert.FromHexString("89504E470D0A1A0A00"));
        var builder = new ExtrasBuilder(_work, _folders, new WallpaperInFolder(_profile), new NoSoftware(new SoftwareEntry("VLC", null, null, "VideoLAN.VLC")));
        var wallpaper = await builder.PrepareAsync(builder.Announce().Single(p => p.Kind == RootKind.Wallpaper), default);
        Assert.Equal(("1 image", WallpaperStyle.Fill), (wallpaper!.Proposal.Summary, wallpaper.Wallpaper));
        Assert.Equal(["fond.png"], Directory.GetFiles(wallpaper.Proposal.Path).Select(Path.GetFileName));
        var software = await builder.PrepareAsync(builder.Announce().Single(p => p.Kind == RootKind.Software), default);
        Assert.Equal(("1\u00A0logiciel", 1), (software!.Proposal.Summary, software.Software!.Count));
        Assert.Contains("VLC", File.ReadAllText(Directory.GetFiles(software.Proposal.Path).Single()));
        Assert.Equal(WallpaperStyle.Fill, new WallpaperStyle("..", false).Checked());
        Assert.Equal(new WallpaperStyle("6", true), new WallpaperStyle("6", true).Checked());
    }

    [Fact]
    public void Ce_qu_il_reste_a_faire_est_explique()
    {
        using var journal = TransferJournal.Create(Path.Combine(_area.Root, "journal.db"));
        journal.SaveRoots([.. new[] { RootKind.Bookmarks, RootKind.SteamGame, RootKind.SteamGame, RootKind.SteamData, RootKind.Wallpaper, RootKind.Software }.Select((k, i) => new TransferRoot(i + 1, k, k.ToString(), "", 1, 1))]);
        foreach (var (id, place) in new[] { (1, @"C:\Ancien PC\Favoris"), (2, @"C:\Steam\steamapps"), (3, @"E:\SteamLibrary\steamapps"), (4, @"C:\Ancien PC\Steam"), (5, @"C:\Ancien PC\Fond"), (6, @"C:\Ancien PC\Logiciels") }) journal.SaveDestination(id, place);
        journal.AddFiles([.. Enumerable.Range(1, 6).Select(i => new ManifestFile(i, i, i is 2 or 3 ? "appmanifest_1.acf" : "f", 1, 0, 0, 0))]);
        Assert.Empty(NextSteps.Read(journal, [], 0, true)); // Rien n'est encore arrivé.
        journal.SaveFinished([.. Enumerable.Range(1, 6).Select(i => new FileEntry { Id = i, RootId = i, Path = "f", Size = 1, State = FileState.Copied, Destination = "f (ancien PC)", Sha256 = new byte[32] })]);
        Assert.Equal(["f (ancien PC)"], journal.ReadArrived(5, 10));

        var steps = NextSteps.Read(journal, [@"C:\Steam\steamapps"], 3, wallpaperApplied: false);
        Assert.Equal([RootKind.Bookmarks, RootKind.Folder, RootKind.SteamGame, RootKind.SteamData, RootKind.Software, RootKind.Wallpaper], steps.Select(s => s.Kind));
        Assert.Contains("ajoutez le disque E:", steps[2].Text);
        Assert.Contains("3\u00A0logiciels ne sont pas installés", steps[4].Text);
        Assert.DoesNotContain(NextSteps.Read(journal, [@"C:\Steam\steamapps", @"E:\SteamLibrary\steamapps"], 0, true), s => s.Text.Contains("ajoutez") || s.Kind is RootKind.Wallpaper or RootKind.Software);
    }

    [Fact]
    public void La_fiche_d_un_jeu_passe_apres_tout_le_reste()
    {
        using var journal = TransferJournal.Create(Path.Combine(_area.Root, "journal.db"));
        journal.SaveRoots([new TransferRoot(1, RootKind.SteamGame, "Jeu", "", 3, 1), new TransferRoot(2, RootKind.Documents, "Documents", "", 2, 1)]);
        const long big = 50L * 1024 * 1024;
        journal.AddFiles(
        [
            new ManifestFile(1, 1, "appmanifest_10.acf", 900, 0, 0, 0), new ManifestFile(2, 1, @"common\Jeu\gros.pak", big, 0, 0, 0), new ManifestFile(3, 1, @"common\Jeu\petit.dll", 10, 0, 0, 0),
            new ManifestFile(4, 2, "appmanifest_10.acf", 900, 0, 0, 0), new ManifestFile(5, 2, "film.mp4", big, 0, 0, 0), // Dans Documents, ce nom n'a rien de spécial.
        ]);
        var queue = new WorkQueue(journal, 5, []);
        var taken = new List<long>();
        while (queue.TryTake(preferLarge: taken.Count % 2 == 0) is { } entry) taken.Add(entry.Id);
        Assert.Equal([2, 3, 4, 5], taken.Order());
        for (int i = 0; i < 3; i++) queue.Completed();
        Assert.Null(queue.TryTake(false)); // Un fichier est encore en route.
        queue.Completed();
        Assert.Equal(1, queue.TryTake(false)!.Id);
        Assert.Null(queue.TryTake(false));
        Assert.False(queue.AllDone);
        queue.Completed();
        Assert.True(queue.AllDone);

        // Un jeu sans sa fiche n'est pas annoncé comme installé.
        journal.SaveDestination(1, @"C:\Steam\steamapps");
        FileEntry Done(long id, string path) => new() { Id = id, RootId = 1, Path = path, Size = 1, State = FileState.Copied, Destination = path, Sha256 = new byte[32] };
        journal.SaveFinished([Done(2, @"common\Jeu\gros.pak")]);
        Assert.Equal("Finir vos jeux Steam", Assert.Single(NextSteps.Read(journal, [], 0, true)).Title);
        journal.SaveFinished([Done(1, "appmanifest_10.acf")]);
        Assert.Equal("Retrouver vos jeux Steam", Assert.Single(NextSteps.Read(journal, [], 0, true)).Title);
    }

    [Fact]
    public void Les_etapes_de_fin_survivent_a_une_fermeture()
    {
        string file = Path.Combine(_area.Root, "journal.db"), pictures = _area.Folder("Fond");
        var wallpaper = new CountingWallpaper();
        using (var journal = TransferJournal.Create(file))
        {
            journal.SaveRoots([new TransferRoot(1, RootKind.Wallpaper, "Fond", "", 1, 1)]);
            journal.AddFiles([new ManifestFile(1, 1, "plage.jpg", 1, 0, 0, 0)]);
            journal.SaveDestination(1, pictures);
            var steps = new FinalSteps(journal);
            steps.Prepare([new SoftwareEntry("VLC", null, null, "VideoLAN.VLC"), new SoftwareEntry("Piège", null, null, "--override \"x\"")], new WallpaperStyle("99", false));
            Assert.Equal([("VLC", "VideoLAN.VLC"), ("Piège", null)], steps.Software.Select(s => (s.Name, s.WingetId)));
            Assert.Null(steps.SoftwareResults);

            // Image en erreur pour l'instant : rien n'est affiché, et ce n'est pas la dernière chance.
            steps.ApplyWallpaper(wallpaper);
            Assert.Equal((0, false), (wallpaper.Applied.Count, steps.WallpaperApplied));
            journal.SaveFinished([new FileEntry { Id = 1, RootId = 1, Path = "plage.jpg", Size = 1, State = FileState.Copied, Destination = "plage (ancien PC).jpg", Sha256 = new byte[32] }]);
            steps.ApplyWallpaper(wallpaper);
            steps.SoftwareResults = [new SoftwareLine("VLC", "Installé", false)];
            steps.Report = @"C:\rapport.html";
        }
        using (var journal = TransferJournal.Open(file))
        {
            var steps = new FinalSteps(journal);
            steps.ApplyWallpaper(wallpaper); // Une seule fois, même si l'utilisateur en a changé depuis.
            Assert.Equal([(Path.Combine(pictures, "plage (ancien PC).jpg"), WallpaperStyle.Fill)], wallpaper.Applied);
            Assert.True(steps.WallpaperApplied);
            Assert.Equal([new SoftwareLine("VLC", "Installé", false)], steps.SoftwareResults);
            Assert.Equal(@"C:\rapport.html", steps.Report);
            journal.SetMeta("logiciels", "{ abîmé");
            Assert.Empty(steps.Software);
        }
    }

    private sealed class CountingWallpaper : IWallpaper
    {
        public List<(string, WallpaperStyle)> Applied { get; } = [];
        public (string File, WallpaperStyle Style)? Read() => null;

        public bool Apply(string file, WallpaperStyle style)
        {
            Applied.Add((file, style));
            return true;
        }
    }

    private static string Snapshot(string folder) =>
        string.Join('\n', Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Order().Select(f => $"{f} {new FileInfo(f).Length} {File.GetLastWriteTimeUtc(f).Ticks} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))}"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _area.Dispose();
    }
}
