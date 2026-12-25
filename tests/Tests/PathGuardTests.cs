using PcSwitch.Core.IO;

namespace PcSwitch.Tests;

public class PathGuardTests
{
    [Theory]
    [InlineData("photo.jpg")]
    [InlineData(@"été\à la plage 🎄\photo.jpg")]
    [InlineData(@"a..b\c...d.txt")]
    [InlineData(".gitignore")]
    [InlineData("…points de suspension…")]
    public void Accepte_les_chemins_normaux_sans_les_changer(string path)
    {
        Assert.True(PathGuard.TryValidate(path, out string safe, out _));
        Assert.Equal(path, safe);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData(@"..\secret.txt")]
    [InlineData(@"a\..\..\secret.txt")]
    [InlineData(@"a\..")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(@"a\.\b")]
    [InlineData(@".. \secret.txt")]
    [InlineData(@"...\secret.txt")]
    [InlineData(@"\Windows\system.ini")]
    [InlineData(@"\\serveur\partage\x")]
    [InlineData(@"\\?\C:\x")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"C:\Windows\x.dll")]
    [InlineData("C:x.dll")]
    [InlineData("a/../../x")]
    [InlineData("/etc/passwd")]
    [InlineData("fichier.txt:flux")]
    [InlineData(@"a\\b")]
    [InlineData(@"a\")]
    [InlineData("a\0b")]
    [InlineData("a\nb")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a|b")]
    [InlineData("<script>")]
    public void Refuse_tout_chemin_dangereux(string? path) => Assert.False(PathGuard.TryValidate(path, out _, out _));

    [Fact]
    public void Refuse_les_noms_trop_longs()
    {
        Assert.False(PathGuard.TryValidate(new string('a', 256), out _, out _));
        Assert.True(PathGuard.TryValidate(new string('a', 255), out _, out _));
        Assert.False(PathGuard.TryValidate(string.Join('\\', Enumerable.Repeat(new string('a', 200), 170)), out _, out _));
    }

    [Theory]
    [InlineData("NUL", "NUL_")]
    [InlineData("nul.txt", "nul_.txt")]
    [InlineData("COM1.log", "COM1_.log")]
    [InlineData("lpt9", "lpt9_")]
    [InlineData("CON .txt", "CON_ .txt")]
    [InlineData("nom.", "nom._")]
    [InlineData("nom ", "nom _")]
    [InlineData(@"aux\x.txt", @"aux_\x.txt")]
    [InlineData("console.txt", "console.txt")]
    [InlineData("COM10.txt", "COM10.txt")]
    public void Rend_utilisables_les_noms_reserves_par_Windows(string path, string expected)
    {
        Assert.True(PathGuard.TryValidate(path, out string safe, out _));
        Assert.Equal(expected, safe);
    }

    [Fact]
    public void L_assemblage_reste_dans_la_destination()
    {
        Assert.Equal(@"D:\Copie\a\b.txt", PathGuard.CombineInside(@"D:\Copie", @"a\b.txt"));
        Assert.Equal(@"D:\b.txt", PathGuard.CombineInside(@"D:\", "b.txt"));
        Assert.Throws<UnsafePathException>(() => PathGuard.CombineInside(@"D:\Copie", @"..\b.txt"));
        Assert.Throws<UnsafePathException>(() => PathGuard.CombineInside(@"D:\Copie", @"a\..\..\Copie2\b.txt"));
    }

    [Fact]
    public void Des_milliers_de_chemins_au_hasard_ne_sortent_jamais()
    {
        const string alphabet = "a.. \\/:C\0*é🎄~$";
        var random = new Random(42);
        int accepted = 0;
        for (int i = 0; i < 200_000; i++)
        {
            string path = string.Concat(Enumerable.Range(0, random.Next(1, 14)).Select(_ => alphabet[random.Next(alphabet.Length)]));
            if (!PathGuard.TryValidate(path, out string safe, out _)) continue;
            accepted++;
            string full = Path.GetFullPath(PathGuard.CombineInside(@"D:\Copie", safe));
            Assert.StartsWith(@"D:\Copie\", full, StringComparison.Ordinal);
        }
        Assert.True(accepted > 1000);
    }

    [Theory]
    [InlineData(@"C:\a\b", @"\\?\C:\a\b")]
    [InlineData(@"\\serveur\part\b", @"\\?\UNC\serveur\part\b")]
    [InlineData(@"\\?\C:\a", @"\\?\C:\a")]
    public void Chemins_etendus(string path, string expected)
    {
        Assert.Equal(expected, LongPath.Extend(path));
        Assert.Equal(LongPath.Strip(path), LongPath.Strip(expected));
    }

    [Fact]
    public void Un_chemin_relatif_n_est_jamais_etendu() => Assert.Throws<ArgumentException>(() => LongPath.Extend(@"dossier\fichier"));
}

public class ConflictNamerTests
{
    [Theory]
    [InlineData("photo.jpg", 0, "photo.jpg")]
    [InlineData("photo.jpg", 1, "photo (ancien PC).jpg")]
    [InlineData("photo.jpg", 2, "photo (ancien PC) (2).jpg")]
    [InlineData("archive.tar.gz", 1, "archive.tar (ancien PC).gz")]
    [InlineData("LISEZMOI", 1, "LISEZMOI (ancien PC)")]
    [InlineData(".gitignore", 1, ".gitignore (ancien PC)")]
    [InlineData("été 🎄.txt", 1, "été 🎄 (ancien PC).txt")]
    public void Nomme_les_fichiers(string name, int attempt, string expected) => Assert.Equal(expected, ConflictNamer.ForFile(name, attempt));

    [Fact]
    public void Nomme_les_dossiers_sans_toucher_au_point() => Assert.Equal("v1.2 (ancien PC)", ConflictNamer.ForDirectory("v1.2", 1));

    [Fact]
    public void Ne_depasse_jamais_255_caracteres_et_ne_coupe_pas_un_emoji()
    {
        foreach (int length in Enumerable.Range(225, 31))
        {
            string stem = string.Concat(Enumerable.Repeat("🎄", length / 2)) + (length % 2 == 1 ? "x" : "");
            string name = ConflictNamer.ForFile(stem[..Math.Min(stem.Length, 250)] + ".jpg", 12);
            Assert.True(name.Length <= 255);
            Assert.EndsWith(" (ancien PC) (12).jpg", name);
            string kept = name[..^" (ancien PC) (12).jpg".Length];
            Assert.False(char.IsHighSurrogate(kept[^1]));
        }
    }
}
