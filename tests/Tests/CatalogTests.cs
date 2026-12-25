using PcSwitch.Core;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Report;
using PcSwitch.Core.Scan;

namespace PcSwitch.Tests;

public class FrenchTextTests
{
    private static string Plain(string text) => text.Replace('\u00A0', ' ').Replace('\u202F', ' ');

    [Theory]
    [InlineData(0, "0 Ko")]
    [InlineData(1, "1 Ko")]
    [InlineData(900 * 1024, "900 Ko")]
    [InlineData(3_355_443, "3,2 Mo")]
    [InlineData(85L * 1024 * 1024, "85 Mo")]
    [InlineData(12_884_901_888, "12 Go")]
    [InlineData(13_314_398_618, "12,4 Go")]
    [InlineData(400L * 1024 * 1024 * 1024, "400 Go")]
    [InlineData(1536L * 1024 * 1024 * 1024, "1,5 To")]
    public void Tailles(long bytes, string expected) => Assert.Equal(expected, Plain(Fr.Size(bytes)));

    [Theory]
    [InlineData(20, "moins d'une minute")]
    [InlineData(60, "1 minute")]
    [InlineData(48 * 60, "48 minutes")]
    [InlineData(3580, "1 h")]
    [InlineData(8100, "2 h 15")]
    [InlineData(7500, "2 h 05")]
    [InlineData(43_200, "12 h")]
    [InlineData(300_000, "3 jours")]
    public void Durees(double seconds, string expected) => Assert.Equal(expected, Plain(Fr.Duration(TimeSpan.FromSeconds(seconds))));

    [Fact]
    public void Nombres_et_listes()
    {
        Assert.Equal("0 fichier", Plain(Fr.Files(0)));
        Assert.Equal("1 fichier", Plain(Fr.Files(1)));
        Assert.Equal("12 483 fichiers", Plain(Fr.Files(12_483)));
        Assert.Equal("Documents et Images", Fr.List(["Documents", "Images"]));
        Assert.Equal("A, B, C et 3 autres", Plain(Fr.List(["A", "B", "C", "D", "E", "F"])));
        Assert.Equal("99 %", Plain(Fr.Percent(0.9999)));
        Assert.Equal("100 %", Plain(Fr.Percent(1)));
    }
}

public class CatalogTests : IDisposable
{
    private readonly TestArea _area = new();
    private readonly string _profile;
    private readonly FolderSetUnder _folders;
    private readonly ExclusionRules _rules;

    public CatalogTests()
    {
        _profile = _area.Folder("marie");
        foreach (string name in new[] { "Desktop", "Documents", "Pictures", "Videos", "Music", "Downloads", "Saved Games", @"AppData\Local" }) Directory.CreateDirectory(Path.Combine(_profile, name));
        _folders = new FolderSetUnder(_profile) { CloudFolders = [Path.Combine(_profile, "OneDrive")] };
        _rules = new ExclusionRules(new SystemLocations { ProgramSettings = [Path.Combine(_profile, "AppData")] });
    }

    private SourceCatalog Catalog(params LocalDrive[] drives) => new(_folders, _rules, () => drives) { IsExternal = root => root.StartsWith('E') };

    [Fact]
    public void Propose_les_dossiers_personnels_et_ce_qu_on_oublierait()
    {
        TestArea.Write(_profile, @"Projets\plan.txt", "x");
        TestArea.Write(_profile, @"OneDrive\note.txt", "x");
        TestArea.Write(_profile, @"scoop\apps\outil.dll", "x");
        TestArea.Write(_profile, @".config\x", "x");
        TestArea.Write(_profile, "liste de courses.txt", "x");

        var found = Catalog(new LocalDrive(@"D:\", "DATA", 1, 2), new LocalDrive(@"E:\", "", 1, 2)).Find();

        Assert.Equal(["Bureau", "Documents", "Images", "Vidéos", "Musique", "Téléchargements"], found.Where(p => p.Group == SourceGroup.Personal).Select(p => p.Label));
        Assert.All(found.Where(p => p.Group == SourceGroup.Personal), p => Assert.True(p.CheckedByDefault));
        Assert.DoesNotContain(found, p => p.Label is "AppData" or ".config" or "Desktop");
        SourceProposal One(string label) => Assert.Single(found, p => p.Label == label);
        Assert.True(One("Projets").CheckedByDefault);
        Assert.Equal((false, SourceHint.AlsoInCloud), (One("OneDrive").CheckedByDefault, One("OneDrive").Hint));
        Assert.Equal((false, SourceHint.LooksLikeProgram), (One("scoop").CheckedByDefault, One("scoop").Hint));
        Assert.Equal(["liste de courses.txt"], One("Fichiers isolés de votre dossier personnel").Include);
        Assert.Equal((true, SourceHint.None), (One("Disque D: (DATA)").CheckedByDefault, One("Disque D: (DATA)").Hint));
        Assert.Equal((false, SourceHint.ExternalDisk), (One("Disque E:").CheckedByDefault, One("Disque E:").Hint));
        Assert.Equal(found.Count, found.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public void Un_dossier_choisi_a_la_main_est_controle()
    {
        var catalog = Catalog();
        catalog.Find();
        string own = _area.Folder("compta");
        var (added, refusal) = catalog.Choose(own);
        Assert.Equal((Reason.None, "compta", SourceHint.AddedByHand), (refusal, added!.Label, added.Hint));
        Assert.Equal(Reason.CoveredElsewhere, catalog.Choose(own).Refusal);
        Assert.Equal(Reason.CoveredElsewhere, catalog.Choose(Path.Combine(_profile, "Documents")).Refusal);
        catalog.Remove(added);
        Assert.Equal(Reason.None, catalog.Choose(own).Refusal);
        Assert.Equal(Reason.SystemFolder, new SourceCatalog(_folders, new ExclusionRules(new SystemLocations { Windows = [@"C:\Windows"] }), () => []).Choose(@"C:\Windows\Web").Refusal);
    }

    [Fact]
    public void Le_disque_de_ce_PC_n_est_pas_un_disque_externe() => Assert.False(UsbDisks.IsUsb(Path.GetPathRoot(Environment.SystemDirectory)!));

    [Fact]
    public void Un_dossier_ajoute_a_part_n_est_plus_compte_dans_son_parent()
    {
        TestArea.Write(_profile, @"Documents\a.txt", "aaaa");
        TestArea.Write(_profile, @"Documents\Compta\b.txt", "bbbbbbbb");
        TestArea.Write(_profile, @"Documents\Compta\2024\c.txt", "cc");
        using var manifest = SourceManifest.Create(Path.Combine(_area.Root, "liste.db"));
        var catalog = Catalog();
        using var analysis = new SourceAnalysis(manifest, _rules);
        var latest = new System.Collections.Concurrent.ConcurrentDictionary<int, (long Files, long Bytes)>();
        analysis.Progressed += (id, totals, done) => { if (done) latest[id] = (totals.Files, totals.Bytes); };

        var found = catalog.Find();
        analysis.Add([.. found]);
        int documents = found.Single(p => p.Label == "Documents").Id;
        Wait(() => latest.Count == found.Count);
        Assert.Equal((3, 14), latest[documents]);

        var (compta, _) = catalog.Choose(Path.Combine(_profile, "Documents", "Compta"));
        analysis.Add(compta!);
        Wait(() => latest.TryGetValue(compta!.Id, out var c) && c == (2, 10) && latest[documents] == (1, 4));

        // « Documents » coché, « Compta » non : le rapport doit le dire.
        analysis.Suspend();
        analysis.Select(new HashSet<int> { documents });
        Assert.Equal((0, 1, 1, 4), manifest.CountSelected());
        Assert.Equal(("Compta", Reason.NotChosen), manifest.SelectedSkippedAfter(0, 10).Select(s => (s.Path, s.Reason)).Single());
        analysis.Select(new HashSet<int> { documents, compta!.Id });
        Assert.Equal(Reason.CoveredElsewhere, manifest.SelectedSkippedAfter(0, 10).Single().Reason);
        Assert.Equal(3, manifest.CountSelected().Files);

        // Retiré : son contenu revient dans « Documents ».
        analysis.Resume();
        analysis.Remove(compta.Id);
        catalog.Remove(compta);
        Wait(() => latest[documents] == (3, 14));
        analysis.Suspend();
        Assert.DoesNotContain(manifest.Roots, r => r.Id == compta.Id);
    }

    [Fact]
    public void Le_rapport_liste_tout_ce_qui_manque_avec_sa_raison()
    {
        using var journal = TransferJournal.Create(Path.Combine(_area.Root, "journal.db"));
        journal.SaveRoots([new TransferRoot(1, RootKind.Documents, "Documents", @"C:\Users\marie\Documents", 4, 4000), new TransferRoot(2, RootKind.Disk, "Disque D: <b>", @"D:\", 1, 10)]);
        journal.SaveDestination(1, @"C:\Users\paul\Documents");
        journal.AddFiles([.. Enumerable.Range(1, 4).Select(i => new ManifestFile(i, 1, $"fichier {i}.txt", 1000, 0, 0, 0)), new ManifestFile(5, 2, "<script>alert(1)</script>.txt", 10, 0, 0, 0)]);
        journal.AddSkipped([new SkippedItem(1, 1, "nuage.docx", false, 5000, Reason.OnlineOnly), new SkippedItem(2, 2, "Windows", true, 0, Reason.SystemFolder), new SkippedItem(3, 2, "Photos", true, 0, Reason.CoveredElsewhere)]);
        FileEntry Entry(long id, FileState state, string? destination) => new() { Id = id, RootId = 1, Path = "", Size = 1000, State = state, Destination = destination, Sha256 = new byte[32], Attempts = 3 };
        journal.SaveFinished([Entry(1, FileState.Copied, "fichier 1.txt"), Entry(2, FileState.Copied, "fichier 2 (ancien PC).txt"), Entry(3, FileState.Identical, "fichier 3.txt")]);
        journal.SaveFailed(Entry(4, FileState.Pending, null), Reason.Locked, null);

        string file = Path.Combine(_area.Root, "rapport.html");
        HtmlReport.Write(file, journal, new ReportDetails { OldPc = "PC de <Marie>", NewPc = "PC-NEUF", When = new DateTime(2026, 12, 25, 17, 5, 0), Completed = false, NotChosen = [new NotChosenItem("Vidéos", @"C:\Users\marie\Videos", 12, 5_000_000_000)] });
        string html = File.ReadAllText(file);

        Assert.Contains("fichier 4.txt", html);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(Reasons.Describe(Reason.Locked)), html);
        Assert.Contains("fichier 2 (ancien PC).txt", html);
        Assert.Contains("nuage.docx", html);
        Assert.Contains("Vid&#233;os", html);
        Assert.Contains(@"C:\Users\paul\Documents", html);
        Assert.Contains("25 d&#233;cembre 2026", html);
        Assert.Contains("&lt;script&gt;", html); // Pas encore copié : listé aussi, et sans danger.
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("<Marie>", html);
        Assert.DoesNotContain("http", html); // Aucun appel extérieur.
        Assert.DoesNotContain(">Photos<", html);
        // Jamais écrasé.
        Assert.Throws<IOException>(() => HtmlReport.Write(file, journal, new ReportDetails { OldPc = "", NewPc = "", When = default, Completed = true }));
    }

    [Fact]
    public void Le_rapport_refait_reprend_le_nom_du_precedent_sans_toucher_aux_autres()
    {
        using var journal = TransferJournal.Create(Path.Combine(_area.Root, "journal.db"));
        string folder = Path.Combine(_area.Root, "Ancien PC");
        var details = new ReportDetails { OldPc = "ANCIEN", NewPc = "NEUF", When = new DateTime(2026, 12, 25, 17, 5, 0), Completed = true };
        string[] Files() => [.. Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];
        string name = TransferResults.SuggestedName(details.When);

        string first = TransferResults.Read(journal, details, folder, null).ReportFile!;
        string second = TransferResults.Read(journal, details with { NewPc = "SECOND" }, folder, first).ReportFile!;
        Assert.Equal(first, second);
        Assert.Equal([name + ".html"], Files());
        Assert.Contains("SECOND", File.ReadAllText(second));

        // Un rapport d'un autre transfert, fait à la même minute, n'est jamais remplacé.
        string other = TransferResults.Read(journal, details, folder, null).ReportFile!;
        Assert.Equal([name + " (2).html", name + ".html"], Files());
        string again = TransferResults.Read(journal, details with { NewPc = "ENCORE" }, folder, other).ReportFile!;
        Assert.Contains("ENCORE", File.ReadAllText(again));
        Assert.Contains("SECOND", File.ReadAllText(first));
        Assert.Equal(2, Files().Length);

        // L'ancienne version est ouverte dans un autre programme : la nouvelle est quand même enregistrée, et annoncée.
        using (new FileStream(again, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var results = TransferResults.Read(journal, details with { NewPc = "DERNIER" }, folder, again);
            Assert.Null(results.UnsavedReport);
            Assert.Contains("DERNIER", File.ReadAllText(results.ReportFile!));
        }
        Assert.Equal(3, Files().Length);
    }

    private static void Wait(Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++) Thread.Sleep(10);
        Assert.True(condition());
    }

    public void Dispose() => _area.Dispose();
}
