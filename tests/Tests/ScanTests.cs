using System.Diagnostics;
using PcSwitch.Core;
using PcSwitch.Core.IO;
using PcSwitch.Core.Scan;

namespace PcSwitch.Tests;

public class ExclusionTests
{
    private static readonly ExclusionRules Rules = new(new SystemLocations
    {
        Windows = [@"C:\Windows", @"C:\ProgramData"],
        Programs = [@"C:\Program Files", @"C:\Program Files (x86)"],
        Temporary = [@"C:\Users\marie\AppData\Local\Temp"],
        ProgramSettings = [@"C:\Users\marie\AppData"],
    });

    [Theory]
    [InlineData(@"C:\Windows", Reason.SystemFolder)]
    [InlineData(@"C:\WINDOWS", Reason.SystemFolder)]
    [InlineData(@"C:\Program Files", Reason.InstalledProgram)]
    [InlineData(@"D:\Program Files (x86)", Reason.InstalledProgram)]
    [InlineData(@"C:\ProgramData", Reason.SystemFolder)]
    [InlineData(@"D:\$RECYCLE.BIN", Reason.RecycleBin)]
    [InlineData(@"D:\System Volume Information", Reason.SystemFolder)]
    [InlineData(@"C:\Users\marie\AppData", Reason.ProgramSettings)]
    [InlineData(@"E:\Users\paul\AppData", Reason.ProgramSettings)]
    [InlineData(@"C:\Users\marie\AppData\Local\Temp", Reason.Temporary)]
    [InlineData(@"C:\Windows.old", Reason.SystemFolder)]
    [InlineData(@"C:\Users\marie\Documents", Reason.None)]
    [InlineData(@"C:\Users\marie\Documents\Windows", Reason.None)]
    [InlineData(@"C:\Users\marie\Documents\Program Files", Reason.None)]
    [InlineData(@"C:\Users\marie\Documents\Caches", Reason.None)]
    [InlineData(@"C:\Users\marie\Documents\AppData", Reason.None)]
    [InlineData(@"D:\Temp", Reason.None)]
    public void Dossiers(string path, Reason expected) => Assert.Equal(expected, Rules.CheckDirectory(path, Path.GetFileName(path)));

    [Fact]
    public void Un_dossier_nomme_Windows_sur_un_disque_de_donnees_est_copie()
    {
        // Aucun System32 dedans : ce sont des fichiers personnels.
        Assert.Equal(Reason.None, Rules.CheckDirectory(@"Q:\Windows", "Windows"));
    }

    [Theory]
    [InlineData(@"C:\pagefile.sys", Reason.SystemFile)]
    [InlineData(@"C:\hiberfil.sys", Reason.SystemFile)]
    [InlineData(@"C:\swapfile.sys", Reason.SystemFile)]
    [InlineData(@"C:\Users\marie\Documents\pagefile.sys", Reason.None)]
    [InlineData(@"C:\Users\marie\NTUSER.DAT", Reason.SystemFile)]
    [InlineData(@"C:\Users\marie\Documents\Thumbs.db", Reason.SystemFile)]
    [InlineData(@"C:\Users\marie\Documents\desktop.ini", Reason.SystemFile)]
    [InlineData(@"C:\Users\marie\Documents\~$lettre.docx", Reason.Temporary)]
    [InlineData(@"C:\Users\marie\Documents\brouillon.TMP", Reason.Temporary)]
    [InlineData(@"C:\Users\marie\Documents\pcswitch-0a1b-3.partial", Reason.Temporary)]
    [InlineData(@"C:\Users\marie\Documents\film.partial", Reason.None)]
    [InlineData(@"C:\Users\marie\Documents\lettre.docx", Reason.None)]
    public void Fichiers(string path, Reason expected) => Assert.Equal(expected, Rules.CheckFile(path, Path.GetFileName(path)));

    [Theory]
    [InlineData(@"C:\Windows\System32", Reason.SystemFolder)]
    [InlineData(@"C:\Program Files\Jeu", Reason.InstalledProgram)]
    [InlineData(@"C:\ProgramData", Reason.SystemFolder)]
    [InlineData(@"D:\", Reason.None)]
    [InlineData(@"D:\Photos", Reason.None)]
    [InlineData(@"C:\Users\marie\AppData\Roaming\Thunderbird", Reason.None)]
    public void Dossier_choisi_a_la_main(string path, Reason expected) => Assert.Equal(expected, Rules.CheckChosenFolder(path));
}

public class ScannerTests : IDisposable
{
    private readonly TestArea _area = new();

    private sealed class Collector : IScanSink
    {
        public readonly List<string> Files = [], Directories = [];
        public readonly Dictionary<string, Reason> Skipped = [];
        public void AddFile(int rootId, string relativePath, long size, long lastWriteTime, long creationTime, uint attributes) => Files.Add(relativePath);
        public void AddDirectory(int rootId, string relativePath, long lastWriteTime, long creationTime, uint attributes) => Directories.Add(relativePath);
        public void AddSkipped(int rootId, string relativePath, bool isDirectory, long size, Reason reason) => Skipped[relativePath] = reason;
    }

    private static readonly ExclusionRules NoRules = new(new SystemLocations());

    private (Collector Found, ScanTotals Totals) Scan(string folder, ExclusionRules? rules = null, params string[] include)
    {
        var found = new Collector();
        var totals = new SourceScanner(rules ?? NoRules).Scan(new ScanRoot { Id = 1, BasePath = folder, Include = include.Length == 0 ? null : include }, found);
        return (found, totals);
    }

    private static void Junction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public void Ne_suit_pas_les_jonctions_meme_en_boucle()
    {
        string root = _area.Folder("s");
        TestArea.Write(root, @"a\1.txt", "un");
        Junction(Path.Combine(root, "a", "boucle"), root);
        Junction(Path.Combine(root, "vers ailleurs"), _area.Folder("ailleurs"));
        TestArea.Write(_area.Folder("ailleurs"), "2.txt", "deux");

        var (found, totals) = Scan(root);

        Assert.Equal([@"a\1.txt"], found.Files);
        Assert.Equal(1, totals.Files);
        Assert.Equal(Reason.LinkNotFollowed, found.Skipped[@"a\boucle"]);
        Assert.Equal(Reason.LinkNotFollowed, found.Skipped["vers ailleurs"]);
    }

    [Fact]
    public void Liste_a_part_les_fichiers_en_ligne_uniquement()
    {
        string root = _area.Folder("s");
        TestArea.Write(root, "local.txt", "ici");
        string cloud = TestArea.Write(root, "cloud.txt", "là-bas");
        File.SetAttributes(cloud, FileAttributes.Offline);

        var (found, totals) = Scan(root);

        Assert.Equal(["local.txt"], found.Files);
        Assert.Equal(Reason.OnlineOnly, found.Skipped["cloud.txt"]);
        Assert.Equal(1, totals.OnlineOnlyFiles);
    }

    [Theory]
    [InlineData(0x400000u)] // RECALL_ON_DATA_ACCESS : contenu absent
    [InlineData(0x40000u)]  // RECALL_ON_OPEN
    [InlineData(0x1000u)]   // OFFLINE
    public void Reconnait_les_marques_OneDrive(uint attribute) => Assert.True(FileAttributesEx.IsOnlineOnly(attribute | 0x20));

    [Fact]
    public void Un_fichier_OneDrive_present_sur_le_disque_n_est_pas_un_lien()
    {
        const uint reparsePoint = 0x400, oneDriveTag = 0x9000701A, junctionTag = 0xA0000003, symlinkTag = 0xA000000C;
        Assert.False(FileAttributesEx.IsLink(reparsePoint, oneDriveTag));
        Assert.True(FileAttributesEx.IsLink(reparsePoint, junctionTag));
        Assert.True(FileAttributesEx.IsLink(reparsePoint, symlinkTag));
        Assert.False(FileAttributesEx.IsOnlineOnly(reparsePoint | 0x80000)); // PINNED : toujours sur l'appareil
    }

    [Fact]
    public void Lit_les_chemins_longs_accents_et_emojis()
    {
        string root = _area.Folder("s");
        string deep = string.Join('\\', Enumerable.Range(0, 8).Select(i => $"niveau {i} " + new string('é', 60)));
        TestArea.Write(root, deep + @"\fichier 🎈.txt", "profond");
        var (found, _) = Scan(root);
        Assert.Equal([deep + @"\fichier 🎈.txt"], found.Files);
        Assert.Equal(8, found.Directories.Count);
    }

    [Fact]
    public void Un_nom_abime_est_signale_avec_sa_vraie_raison()
    {
        // Windows accepte un nom contenant une moitié d'emoji (nom tronqué par un programme).
        string root = _area.Folder("s");
        TestArea.Write(root, "photo \uD83C.jpg", "x");
        TestArea.Write(root, "dossier \uDF84\\dedans.txt", "x");
        TestArea.Write(root, "entier 🎄.jpg", "x");
        var (found, totals) = Scan(root);
        Assert.Equal(["entier 🎄.jpg"], found.Files);
        Assert.Equal(2, totals.Unreadable);
        Assert.Equal(Reason.UnreadableName, found.Skipped["photo \uD83C.jpg"]);
        Assert.Equal(Reason.UnreadableName, found.Skipped["dossier \uDF84"]);
        Assert.True(Reasons.IsError(Reason.UnreadableName));
    }

    [Fact]
    public void Ne_compte_pas_deux_fois_un_dossier_propose_ailleurs()
    {
        string root = _area.Folder("s");
        TestArea.Write(root, @"Photos\1.jpg", "x");
        TestArea.Write(root, @"Autre\2.jpg", "x");
        var rules = new ExclusionRules(new SystemLocations());
        rules.SetCategories([Path.Combine(root, "Photos")]);
        var (found, _) = Scan(root, rules);
        Assert.Equal([@"Autre\2.jpg"], found.Files);
        Assert.Equal(Reason.CoveredElsewhere, found.Skipped["Photos"]);
    }

    [Fact]
    public void Peut_se_limiter_a_une_partie_du_dossier()
    {
        string root = _area.Folder("steamapps");
        TestArea.Write(root, @"common\Jeu A\a.pak", "a");
        TestArea.Write(root, @"common\Jeu B\b.pak", "b");
        TestArea.Write(root, "appmanifest_1.acf", "m");
        TestArea.Write(root, "appmanifest_2.acf", "m");
        var (found, _) = Scan(root, null, @"common\Jeu A", "appmanifest_1.acf", @"common\absent");
        Assert.Equal([@"appmanifest_1.acf", @"common\Jeu A\a.pak"], found.Files.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Signale_un_dossier_illisible()
    {
        var (found, totals) = Scan(Path.Combine(_area.Root, "n'existe pas"));
        Assert.Equal(1, totals.Unreadable);
        Assert.NotEmpty(found.Skipped);
    }

    [Fact]
    public void Les_dossiers_personnels_viennent_de_Windows()
    {
        var folders = new WindowsKnownFolders();
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory).TrimEnd('\\'), folders.Find(KnownFolder.Desktop), ignoreCase: true);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments).TrimEnd('\\'), folders.Find(KnownFolder.Documents), ignoreCase: true);
        Assert.NotNull(folders.Find(KnownFolder.Downloads));
    }

    public void Dispose() => _area.Dispose();
}
