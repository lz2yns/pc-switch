using System.Diagnostics;
using System.Security.Cryptography;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Platform;
using PcSwitch.TestHost;

namespace PcSwitch.Tests;

public class CopyTests : IDisposable
{
    private readonly CopyRig _rig = new();
    private const int Block = 64 * 1024;

    public void Dispose() => _rig.Dispose();

    [Fact]
    public void Copie_fidelement_noms_difficiles_tailles_limites_dates_et_attributs()
    {
        string s = _rig.Source;
        int seed = 0;
        foreach (int size in new[] { 0, 1, Block - 1, Block, Block + 1, 2 * Block, 2 * Block + 1, 10 * Block + 17 })
            TestArea.Write(s, $@"tailles\{size}.bin", TestArea.Random(++seed, size));
        TestArea.Write(s, "Noël 🎄 — été à la plage, œuvre naïve.txt", "accents");
        TestArea.Write(s, "e\u0301 décomposé.txt", "é en deux caractères");
        TestArea.Write(s, "é décomposé.txt", "é en un caractère");
        TestArea.Write(s, @"中文\Русский\عربى\👨‍👩‍👧‍👦.txt", "monde entier");
        TestArea.Write(s, string.Join('\\', Enumerable.Repeat(new string('n', 200), 5)) + @"\profond.txt", "plus de 1000 caractères");
        TestArea.Write(s, new string('m', 251) + ".txt", "nom de 255 caractères");
        TestArea.Write(s, " espace devant.txt", "x");
        TestArea.Write(s, "point final.", "x");
        string hidden = TestArea.Write(s, "caché.txt", "x"), readOnly = TestArea.Write(s, "lecture seule.txt", "x");
        Directory.CreateDirectory(Path.Combine(s, "vide", "encore vide"));
        var date = new DateTime(1998, 7, 12, 21, 0, 0, DateTimeKind.Utc).AddTicks(1234567);
        foreach (string file in new[] { hidden, readOnly })
        {
            File.SetCreationTimeUtc(file, date.AddYears(-1));
            File.SetLastWriteTimeUtc(file, date);
        }
        File.SetAttributes(hidden, FileAttributes.Hidden);
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var before = FolderSnapshot.Take(s);

        _rig.Scan();
        Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));

        // « point final. » est le seul nom adapté : Windows ne sait pas l'ouvrir normalement.
        var expected = FolderSnapshot.Take(s);
        expected.Items["point final._"] = expected.Items["point final."];
        expected.Items.Remove("point final.");
        Assert.Empty(expected.Differences(FolderSnapshot.Take(_rig.Destination)));
        Assert.Empty(before.Differences(FolderSnapshot.Take(s)));
        Assert.Equal(before.Items.Values.Count(i => !i.IsDirectory), snapshot.CopiedFiles);
        Assert.Equal(1.0, snapshot.Fraction);
        Assert.Equal(0, snapshot.SecondsLeft);
    }

    [Fact]
    public void L_empreinte_du_journal_est_bien_celle_du_fichier()
    {
        TestArea.Write(_rig.Source, "abc.txt", "abc");
        TestArea.Write(_rig.Source, "vide.txt", "");
        byte[] big = TestArea.Random(7, 5 * Block + 3);
        TestArea.Write(_rig.Source, "gros.bin", big);
        _rig.Scan();
        _rig.Run();
        var byName = Enumerable.Range(1, 3).Select(i => _rig.Journal.Find(i)!).ToDictionary(e => e.Path);
        // Valeurs de référence publiées pour SHA-256.
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", Convert.ToHexStringLower(byName["abc.txt"].Sha256!));
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", Convert.ToHexStringLower(byName["vide.txt"].Sha256!));
        Assert.Equal(SHA256.HashData(big), byName["gros.bin"].Sha256);
        Assert.All(byName.Values, e => Assert.Equal(FileState.Copied, e.State));
    }

    [Fact]
    public void Ignore_les_fichiers_deja_presents_a_l_identique()
    {
        byte[] big = TestArea.Random(1, 6 * Block);
        foreach (string side in new[] { _rig.Source, _rig.Destination })
        {
            TestArea.Write(side, @"d\petit.txt", "pareil");
            TestArea.Write(side, @"d\gros.bin", big);
            TestArea.Write(side, @"d\vide.txt", "");
        }
        File.SetLastWriteTimeUtc(Path.Combine(_rig.Destination, @"d\petit.txt"), new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var before = FolderSnapshot.Take(_rig.Destination);
        _rig.Scan();
        Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));
        Assert.Equal(3, snapshot.IdenticalFiles);
        Assert.Equal(0, snapshot.CopiedFiles);
        Assert.Empty(before.Differences(FolderSnapshot.Take(_rig.Destination)));
        Assert.Equal(0, _rig.Disk.Written); // Rien n'a été écrit, pas même le gros fichier.
    }

    [Fact]
    public void Garde_les_deux_versions_quand_le_contenu_differe()
    {
        byte[] bigOld = TestArea.Random(1, 6 * Block), bigNew = TestArea.Random(2, 6 * Block);
        TestArea.Write(_rig.Source, "photo.jpg", "ancienne");
        TestArea.Write(_rig.Source, "film.mkv", bigOld);
        TestArea.Write(_rig.Source, "notes.txt", "ancienne");
        TestArea.Write(_rig.Destination, "photo.jpg", "nouvelle");
        TestArea.Write(_rig.Destination, "film.mkv", bigNew);
        TestArea.Write(_rig.Destination, "notes.txt", "nouvelles notes");
        TestArea.Write(_rig.Destination, "notes (ancien PC).txt", "encore autre chose");
        var before = FolderSnapshot.Take(_rig.Destination);

        _rig.Scan();
        Assert.Equal(EngineOutcome.Completed, _rig.Run());

        Assert.Equal("ancienne", _rig.ReadNew("photo (ancien PC).jpg"));
        Assert.Equal("ancienne", _rig.ReadNew("notes (ancien PC) (2).txt"));
        Assert.Equal(bigOld, File.ReadAllBytes(Path.Combine(_rig.Destination, "film (ancien PC).mkv")));
        var after = FolderSnapshot.Take(_rig.Destination);
        foreach (var (path, item) in before.Items) Assert.Equal(item, after.Items[path]);
        Assert.Equal(7, after.Items.Count);
        Assert.Equal(3, _rig.Journal.ReadRenamed().Count);
    }

    [Fact]
    public void Un_second_transfert_ne_cree_pas_de_doublon()
    {
        TestArea.Write(_rig.Source, "photo.jpg", "ancienne");
        TestArea.Write(_rig.Source, "gros.bin", TestArea.Random(1, 3 * Block));
        TestArea.Write(_rig.Destination, "photo.jpg", "nouvelle");
        TestArea.Write(_rig.Destination, "gros.bin", TestArea.Random(2, 3 * Block));
        _rig.Scan();
        _rig.Run();
        var after = FolderSnapshot.Take(_rig.Destination);
        _rig.Manifest.Dispose();
        _rig.Journal.Dispose();
        _rig.Scan(); // Nouveau transfert, nouveau journal.
        _rig.Run(out var second);
        Assert.Equal(2, second.IdenticalFiles);
        Assert.Empty(after.Differences(FolderSnapshot.Take(_rig.Destination)));
    }

    [Fact]
    public void Un_dossier_et_un_fichier_du_meme_nom_cohabitent()
    {
        TestArea.Write(_rig.Source, @"Photos\1.jpg", "un");
        TestArea.Write(_rig.Source, "notes.txt", "texte");
        TestArea.Write(_rig.Destination, "Photos", "je suis un fichier");
        TestArea.Write(_rig.Destination, @"notes.txt\dedans.txt", "je suis dans un dossier");
        _rig.Scan();
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        Assert.Equal("un", _rig.ReadNew(@"Photos (ancien PC)\1.jpg"));
        Assert.Equal("texte", _rig.ReadNew("notes (ancien PC).txt"));
        Assert.Equal("je suis un fichier", _rig.ReadNew("Photos"));
        Assert.Equal("je suis dans un dossier", _rig.ReadNew(@"notes.txt\dedans.txt"));
    }

    [Fact]
    public void N_ecrit_jamais_a_travers_une_jonction_de_la_destination()
    {
        string outside = _rig.Area.Folder("ailleurs");
        TestArea.Write(_rig.Source, @"Photos\1.jpg", "un");
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(_rig.Destination, "Photos")}\" \"{outside}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!)
            process.WaitForExit();
        _rig.Scan();
        _rig.Run();
        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Assert.Equal("un", _rig.ReadNew(@"Photos (ancien PC)\1.jpg"));
    }

    [Fact]
    public void Refuse_les_chemins_dangereux_envoyes_par_l_autre_PC()
    {
        TestArea.Write(_rig.Source, "bon.txt", "bon");
        _rig.Scan();
        string[] evil = [@"..\dehors.txt", @"a\..\..\dehors.txt", @"C:\dehors.txt", @"\\serveur\x", "bon.txt:flux", "/dehors.txt"];
        _rig.Journal.AddFiles([.. evil.Select((path, i) => new ManifestFile(100 + i, 1, path, 3, 0, 0, 0))]);
        _rig.Journal.AddDirectories([new ManifestDirectory(100, 1, @"..\dossier dehors", 0, 0, 0)]);
        Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));
        Assert.Equal(evil.Length, snapshot.FailedFiles);
        Assert.All(_rig.Journal.ReadFailures(), f => Assert.Equal(Reason.UnsafePath, f.Reason));
        Assert.Equal(["bon.txt"], _rig.AllNewFiles());
        Assert.False(File.Exists(Path.Combine(_rig.Area.Root, "dehors.txt")));
        Assert.False(Directory.Exists(Path.Combine(_rig.Area.Root, "dossier dehors")));
        Assert.Contains(_rig.Journal.ReadSkipped(), i => i.Reason == Reason.UnsafePath);
    }
}

public class ResumeTests : IDisposable
{
    private readonly CopyRig _rig = new();
    private const int Block = 64 * 1024;

    public void Dispose() => _rig.Dispose();

    private void ManyFiles(int small = 300, int largeBlocks = 200)
    {
        for (int i = 0; i < small; i++) TestArea.Write(_rig.Source, $@"petits\{i % 7}\fichier {i}.dat", TestArea.Random(i, i * 53 % 9000));
        if (largeBlocks > 0) TestArea.Write(_rig.Source, "gros.bin", TestArea.Random(99, largeBlocks * Block + 777));
    }

    [Fact]
    public void Pause_puis_reprise_dans_la_meme_application()
    {
        ManyFiles();
        _rig.Scan();
        using var pause = new CancellationTokenSource();
        _rig.BlockRead = (path, position) => { if (path.EndsWith("gros.bin") && position > 100 * Block) pause.Cancel(); };
        using var engine = new ReceiverEngine(_rig.Journal, _rig.Options, _rig.Disk);
        using var server = new SourceLaneServer(_rig.Manifest, _rig.Options) { BlockRead = _rig.BlockRead };
        Assert.Equal(EngineOutcome.Stopped, engine.Run(new LocalLaneSource(server), pause.Token));
        Assert.False(_rig.ExistsNew("gros.bin"));
        Assert.Equal(EngineOutcome.Completed, engine.Run(new LocalLaneSource(server), CancellationToken.None));
        _rig.AssertIdentical();
        AssertNotRestarted();
    }

    [Fact]
    public void Reprise_apres_fermeture_des_deux_applications()
    {
        ManyFiles();
        _rig.Scan();
        for (int round = 1; round <= 3; round++)
        {
            using var stop = new CancellationTokenSource();
            int limit = round * 50 * Block;
            _rig.BlockRead = (path, position) => { if (path.EndsWith("gros.bin") && position > limit) stop.Cancel(); };
            Assert.Equal(EngineOutcome.Stopped, _rig.Run(stop.Token));
            _rig.ReopenDatabases();
        }
        _rig.BlockRead = null;
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        _rig.AssertIdentical();
        AssertNotRestarted();
    }

    /// <summary>Le total écrit dépasse à peine le total à copier : rien n'est reparti de zéro.</summary>
    private void AssertNotRestarted()
    {
        long total = _rig.Journal.ReadTotals().Bytes;
        Assert.InRange(_rig.Disk.Written, total, total + total / 5);
    }

    [Fact]
    public void Si_l_original_change_pendant_la_coupure_tout_le_fichier_est_recopie()
    {
        ManyFiles(small: 0);
        _rig.Scan();
        using (var stop = new CancellationTokenSource())
        {
            _rig.BlockRead = (_, position) => { if (position > 100 * Block) stop.Cancel(); };
            _rig.Run(stop.Token);
        }
        _rig.BlockRead = null;
        _rig.ReopenDatabases();
        byte[] changed = TestArea.Random(5, 150 * Block);
        TestArea.Write(_rig.Source, "gros.bin", changed);
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        Assert.Equal(changed, File.ReadAllBytes(Path.Combine(_rig.Destination, "gros.bin")));
        Assert.Equal(["gros.bin"], _rig.AllNewFiles());
    }

    [Fact]
    public void Un_fichier_partiel_abime_entre_temps_est_detecte_et_recopie()
    {
        ManyFiles(small: 0);
        _rig.Scan();
        using (var stop = new CancellationTokenSource())
        {
            _rig.BlockRead = (_, position) => { if (position > 100 * Block) stop.Cancel(); };
            _rig.Run(stop.Token);
        }
        _rig.BlockRead = null;
        _rig.ReopenDatabases();
        string partial = Directory.GetFiles(_rig.Destination, "*.partial").Single();
        using (var stream = File.OpenWrite(partial))
        {
            stream.Position = 5 * Block;
            stream.WriteByte(0xEE);
            stream.WriteByte(0x11);
        }
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        _rig.AssertIdentical();
        Assert.Equal(["gros.bin"], _rig.AllNewFiles());
    }

    [Fact]
    public void Arret_brutal_entre_la_verification_et_le_renommage()
    {
        ManyFiles(small: 40, largeBlocks: 3);
        _rig.Scan();
        _rig.Disk.CrashOnRename = 20;
        Assert.NotEqual(EngineOutcome.Completed, _rig.Run());
        Assert.NotEmpty(_rig.Journal.ReadInState(FileState.Verified));
        _rig.Disk.CrashOnRename = -1;
        _rig.ReopenDatabases();
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        _rig.AssertIdentical();
    }

    [Fact]
    public void Copie_abimee_par_une_coupure_de_courant_refaite_mais_fichier_modifie_par_l_utilisateur_preserve()
    {
        TestArea.Write(_rig.Source, "abime.txt", "contenu correct");
        TestArea.Write(_rig.Source, "modifie.txt", "version de l'ancien PC");
        TestArea.Write(_rig.Source, "intact.txt", "intact");
        _rig.Scan();
        Assert.Equal(EngineOutcome.Completed, _rig.Run());

        // Coupure de courant : même taille et même date, mais des zéros à la place du contenu.
        string damaged = Path.Combine(_rig.Destination, "abime.txt");
        var date = File.GetLastWriteTimeUtc(damaged);
        File.WriteAllBytes(damaged, new byte["contenu correct".Length]);
        File.SetLastWriteTimeUtc(damaged, date);
        File.WriteAllText(Path.Combine(_rig.Destination, "modifie.txt"), "l'utilisateur a écrit ici");
        _rig.Journal.SetMeta("session_ouverte", "1");
        _rig.ReopenDatabases();

        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        Assert.Equal("contenu correct", _rig.ReadNew("abime.txt"));
        Assert.Equal("intact", _rig.ReadNew("intact.txt"));
        Assert.Equal("l'utilisateur a écrit ici", _rig.ReadNew("modifie.txt"));
        Assert.Equal("version de l'ancien PC", _rig.ReadNew("modifie (ancien PC).txt"));
        Assert.Equal(4, _rig.AllNewFiles().Length);
    }

    /// <summary>Remplace le contenu par des zéros, avec la même taille et la même date : seule une relecture peut le voir.</summary>
    private static void Damage(string file)
    {
        var date = File.GetLastWriteTimeUtc(file);
        File.WriteAllBytes(file, new byte[new FileInfo(file).Length]);
        File.SetLastWriteTimeUtc(file, date);
    }

    /// <summary>Copie finie, puis état du journal comme si l'application avait été arrêtée brutalement pendant ce démarrage de Windows.</summary>
    private string StopBrutally(string windowsRun)
    {
        for (int i = 0; i < 20; i++) TestArea.Write(_rig.Source, $"f{i}.txt", "contenu " + i);
        _rig.Scan();
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        string damaged = Path.Combine(_rig.Destination, "f7.txt");
        Damage(damaged);
        _rig.Journal.SetMeta("session_ouverte", windowsRun);
        _rig.ReopenDatabases();
        _rig.Disk.Reads = 0;
        return damaged;
    }

    [Fact]
    public void Application_arretee_sans_redemarrage_de_Windows_rien_a_relire()
    {
        StopBrutally(WindowsRun.Current());
        Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));
        Assert.Equal((0, 0), (_rig.Disk.Reads, snapshot.FilesToCheck));
    }

    [Fact]
    public void Windows_redemarre_les_fichiers_recents_sont_relus_meme_si_la_verification_est_interrompue()
    {
        StopBrutally("12|" + DateTime.UtcNow.AddHours(-5).Ticks);
        using (var stopped = new CancellationTokenSource())
        {
            stopped.Cancel();
            Assert.Equal(EngineOutcome.Stopped, _rig.Run(stopped.Token));
        }
        _rig.ReopenDatabases(); // Toujours le même démarrage de Windows, mais la vérification n'a pas été finie.
        Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));
        Assert.Equal((20, 20), (snapshot.CheckedFiles, snapshot.FilesToCheck));
        _rig.AssertIdentical();
    }

    [Fact]
    public void Disque_debranche_d_un_coup_ses_derniers_fichiers_sont_relus_a_son_retour()
    {
        for (int i = 0; i < 300; i++) TestArea.Write(_rig.Source, $"f{i:000}.txt", "contenu " + i);
        _rig.Scan();
        _rig.Disk.CreationDelay = TimeSpan.FromMilliseconds(25); // Assez lent pour débrancher en route, même sur un PC très occupé.
        var copying = Task.Run(() => _rig.Run());
        TwoPcs.Until(() => _rig.AllNewFiles().Count(f => f.EndsWith(".txt", StringComparison.Ordinal)) > 30, "copie commencée");
        _rig.Disk.Unplugged = true;
        Assert.Equal(EngineOutcome.DestinationLost, copying.GetAwaiter().GetResult());
        Damage(Path.Combine(_rig.Destination, _rig.AllNewFiles().First(f => f.EndsWith(".txt", StringComparison.Ordinal)))); // Resté dans la mémoire du disque.
        _rig.Disk.Unplugged = false;
        _rig.Disk.CreationDelay = TimeSpan.Zero;
        Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));
        Assert.True(snapshot.FilesToCheck > 20);
        _rig.AssertIdentical();
    }

    [Fact]
    public void Demarrages_de_Windows_reconnus()
    {
        string now = WindowsRun.Current();
        Assert.True(WindowsRun.IsSame(now, WindowsRun.Current()));
        Assert.False(WindowsRun.IsSame(null, now));
        Assert.False(WindowsRun.IsSame("1", now));
        long started = long.Parse(now.Split('|')[1]);
        Assert.True(WindowsRun.IsSame($"7|{started}", $"7|{started + TimeSpan.TicksPerSecond}"));
        Assert.False(WindowsRun.IsSame($"6|{started}", $"7|{started}"));
        Assert.False(WindowsRun.IsSame($"7|{started}", $"7|{started + 20 * TimeSpan.TicksPerSecond}"));
    }

    [Fact]
    public void Pause_immediate_meme_avec_beaucoup_de_petits_fichiers_en_attente()
    {
        for (int i = 0; i < 400; i++) TestArea.Write(_rig.Source, $"f{i}.txt", "contenu " + i);
        _rig.Scan();
        _rig.Disk.CreationDelay = TimeSpan.FromMilliseconds(50); // 4 à la fois : tout écrire prendrait 5 secondes.
        using var pause = new CancellationTokenSource();
        var copying = Task.Run(() => _rig.Run(pause.Token));
        TwoPcs.Until(() => _rig.AllNewFiles().Length > 8, "copie commencée");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        pause.Cancel();
        Assert.Equal(EngineOutcome.Stopped, copying.GetAwaiter().GetResult());
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 1.5);
        Assert.InRange(_rig.AllNewFiles().Length, 8, 250);
        _rig.Disk.CreationDelay = TimeSpan.Zero;
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        _rig.AssertIdentical();
    }

    [Fact]
    public void Disque_plein_arret_propre_puis_reprise()
    {
        ManyFiles();
        _rig.Scan();
        _rig.Disk.Capacity = 7_000_000;
        Assert.Equal(EngineOutcome.DiskFull, _rig.Run());

        // Aucun fichier portant un nom définitif n'est incomplet ou faux.
        var source = FolderSnapshot.Take(_rig.Source);
        int complete = 0;
        foreach (var (path, item) in FolderSnapshot.Take(_rig.Destination).Items)
        {
            if (item.IsDirectory || PartialNames.IsPartial(LongPath.NameOf(path))) continue;
            Assert.Equal(source.Items[path].Sha256, item.Sha256);
            complete++;
        }
        // Le disque peut se remplir avant le premier fichier terminé : l'important est que tout ne soit pas passé.
        Assert.InRange(complete, 0, source.Items.Values.Count(i => !i.IsDirectory) - 1);
        Assert.True(_rig.Disk.Written > 1_000_000);

        // Toujours plein : on ne tourne pas en rond.
        _rig.ReopenDatabases();
        Assert.Equal(EngineOutcome.DiskFull, _rig.Run());

        _rig.Disk.Capacity = long.MaxValue;
        _rig.ReopenDatabases();
        Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));
        Assert.Equal(0, snapshot.FailedFiles);
        _rig.AssertIdentical();
    }

    [Fact]
    public void Flux_coupes_sans_arret_rien_n_est_perdu()
    {
        ManyFiles(small: 600, largeBlocks: 120);
        _rig.Scan();
        using var server = new SourceLaneServer(_rig.Manifest, _rig.Options);
        var lanes = new UnreliableLanes(new LocalLaneSource(server), seed: 3);
        using var engine = new ReceiverEngine(_rig.Journal, _rig.Options, _rig.Disk);
        Assert.Equal(EngineOutcome.Completed, engine.Run(lanes, CancellationToken.None));
        Assert.True(lanes.Cuts > 5, $"{lanes.Cuts} coupures seulement");
        Assert.Equal(0, engine.Snapshot().FailedFiles);
        _rig.AssertIdentical();
    }

    /// <summary>Flux dont la connexion casse après un nombre d'octets tiré au hasard.</summary>
    private sealed class UnreliableLanes(ILaneSource inner, int seed) : ILaneSource
    {
        private readonly Random _random = new(seed);
        private int _cuts;
        public int Cuts => _cuts;

        public Stream Open(CancellationToken ct)
        {
            long limit;
            lock (_random) limit = _random.Next(10_000, 1_500_000);
            return new CuttingStream(inner.Open(ct), limit, () => Interlocked.Increment(ref _cuts));
        }

        public void SetTarget(int lanes) => inner.SetTarget(lanes);
    }

    private sealed class CuttingStream(Stream inner, long limit, Action onCut) : Stream
    {
        private long _left = limit;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_left <= 0)
            {
                onCut();
                inner.Dispose();
                throw new IOException("Câble débranché");
            }
            int n = inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
            _left -= n;
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Flush() => inner.Flush();
        protected override void Dispose(bool disposing) => inner.Dispose();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

public class TroubleTests : IDisposable
{
    private readonly CopyRig _rig = new();
    private const int Block = 64 * 1024;

    public void Dispose() => _rig.Dispose();

    [Fact]
    public void Fichier_verrouille_trois_essais_puis_rapport_puis_reessayer()
    {
        string locked = TestArea.Write(_rig.Source, "verrouillé.docx", "important");
        string lockedBig = TestArea.Write(_rig.Source, "verrouillé.pst", TestArea.Random(1, 4 * Block));
        TestArea.Write(_rig.Source, "libre.txt", "libre");
        _rig.Scan();
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(lockedBig, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));
            Assert.Equal(2, snapshot.FailedFiles);
        }
        var failures = _rig.Journal.ReadFailures();
        Assert.All(failures, f => Assert.Equal(Reason.Locked, f.Reason));
        Assert.All(failures, f => Assert.Contains("Fermez ce programme", Reasons.Describe(f.Reason)));
        Assert.Equal(3, _rig.Journal.Find(1)!.Attempts + _rig.Journal.Find(2)!.Attempts + _rig.Journal.Find(3)!.Attempts - 3);
        Assert.Equal(["libre.txt"], _rig.AllNewFiles());

        Assert.Equal(2, _rig.Journal.RetryFailed());
        Assert.Equal(EngineOutcome.Completed, _rig.Run(out var second));
        Assert.Equal(0, second.FailedFiles);
        _rig.AssertIdentical();
    }

    /// <summary>Une messagerie ou une base de données laisse ouvrir son fichier, mais en interdit une partie.</summary>
    [Fact]
    public void Fichier_verrouille_en_partie_seulement()
    {
        string small = TestArea.Write(_rig.Source, "comptes.mdb", TestArea.Random(1, 5000));
        string big = TestArea.Write(_rig.Source, "courrier.pst", TestArea.Random(2, 9 * Block));
        _rig.Scan();
        using (var first = File.Open(small, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (var second = File.Open(big, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            first.Lock(1000, 10);
            second.Lock(5 * Block, 100);
            Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));
            Assert.Equal(2, snapshot.FailedFiles);
        }
        Assert.All(_rig.Journal.ReadFailures(), f => Assert.Equal(Reason.Locked, f.Reason));
        Assert.Empty(_rig.AllNewFiles());
        Assert.Equal(2, _rig.Journal.RetryFailed());
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        _rig.AssertIdentical();
    }

    [Fact]
    public void Fichier_disparu_depuis_l_analyse()
    {
        string gone = TestArea.Write(_rig.Source, "parti.txt", "x");
        TestArea.Write(_rig.Source, "reste.txt", "y");
        _rig.Scan();
        File.Delete(gone);
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        var failure = Assert.Single(_rig.Journal.ReadFailures());
        Assert.Equal((Reason.Vanished, "parti.txt"), (failure.Reason, failure.Path));
    }

    [Fact]
    public void Gros_fichier_modifie_pendant_la_copie_puis_recopie()
    {
        string path = TestArea.Write(_rig.Source, "film.mkv", TestArea.Random(1, 40 * Block));
        byte[] final = TestArea.Random(2, 35 * Block + 5);
        _rig.Scan();
        int changed = 0;
        _rig.BlockRead = (_, position) =>
        {
            // L'utilisateur enregistre une nouvelle version pendant que l'ancienne part.
            if (position > 20 * Block && Interlocked.Exchange(ref changed, 1) == 0) File.WriteAllBytes(path, final);
        };
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        Assert.Equal(1, changed);
        Assert.Equal(final, File.ReadAllBytes(Path.Combine(_rig.Destination, "film.mkv")));
        Assert.Equal(["film.mkv"], _rig.AllNewFiles());
    }

    [Theory]
    [InlineData(500)]
    [InlineData(20 * Block)]
    public void Modification_sournoise_meme_taille_et_meme_date_detectee(int size)
    {
        // Un programme garde le fichier ouvert et le modifie en remettant la date : seule une relecture peut le voir.
        string path = TestArea.Write(_rig.Source, "base.db", TestArea.Random(1, size));
        var date = File.GetLastWriteTimeUtc(path);
        _rig.Scan();
        using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1);
        int changed = 0;
        _rig.BlockRead = (_, position) =>
        {
            if (position < size || Interlocked.Exchange(ref changed, 1) != 0) return;
            writer.Position = 10;
            writer.WriteByte(0x55);
            writer.WriteByte(0xAA);
            writer.Flush(true);
            File.SetLastWriteTimeUtc(writer.SafeFileHandle, date);
        };
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        Assert.Equal(1, changed);
        writer.Position = 0;
        byte[] now = new byte[size];
        writer.ReadExactly(now);
        Assert.Equal(now, File.ReadAllBytes(Path.Combine(_rig.Destination, "base.db")));
    }

    [Fact]
    public void Fichier_qui_change_sans_arret_va_dans_le_rapport()
    {
        string path = TestArea.Write(_rig.Source, "journal.log", TestArea.Random(1, 5 * Block));
        _rig.Scan();
        using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1);
        _rig.BlockRead = (_, _) => { lock (writer) { writer.WriteByte(1); writer.Flush(true); } };
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        Assert.Equal(Reason.KeepsChanging, Assert.Single(_rig.Journal.ReadFailures()).Reason);
        Assert.Empty(_rig.AllNewFiles());
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(10 * Block)]
    public void Ecriture_abimee_une_fois_detectee_et_refaite(int size)
    {
        TestArea.Write(_rig.Source, "x.bin", TestArea.Random(1, size));
        _rig.Scan();
        _rig.Disk.Corrupt = (write, _) => write == 1;
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        _rig.AssertIdentical();
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(10 * Block)]
    public void Ecriture_toujours_abimee_jamais_presentee_comme_copiee(int size)
    {
        TestArea.Write(_rig.Source, "x.bin", TestArea.Random(1, size));
        _rig.Scan();
        _rig.Disk.Corrupt = (_, offset) => offset == 0;
        Assert.Equal(EngineOutcome.Completed, _rig.Run(out var snapshot));
        Assert.Equal(1, snapshot.FailedFiles);
        Assert.Equal(Reason.HashMismatch, Assert.Single(_rig.Journal.ReadFailures()).Reason);
        Assert.Empty(_rig.AllNewFiles());
    }

    [Fact]
    public void Ecriture_refusee_pour_un_fichier_les_autres_passent()
    {
        TestArea.Write(_rig.Source, "a.txt", "a");
        TestArea.Write(_rig.Source, "b.txt", "b");
        _rig.Scan();
        _rig.Disk.RefuseCreation = path => path.EndsWith("-1.partial");
        Assert.Equal(EngineOutcome.Completed, _rig.Run());
        Assert.Equal(Reason.WriteError, Assert.Single(_rig.Journal.ReadFailures()).Reason);
        Assert.Single(_rig.AllNewFiles());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Un_ancien_PC_qui_envoie_n_importe_quoi_ne_fait_rien_ecrire(int kind)
    {
        TestArea.Write(_rig.Source, "x.bin", TestArea.Random(1, 3 * Block));
        _rig.Scan();
        using var engine = new ReceiverEngine(_rig.Journal, _rig.Options with { ReconnectDelay = TimeSpan.Zero }, _rig.Disk);
        Assert.Equal(EngineOutcome.Completed, engine.Run(new HostileLanes(kind), CancellationToken.None));
        Assert.Equal(1, engine.Snapshot().FailedFiles);
        Assert.Empty(_rig.AllNewFiles());
    }

    private sealed class HostileLanes(int kind) : ILaneSource
    {
        public Stream Open(CancellationToken ct)
        {
            var (near, far) = MemoryDuplex.Create();
            new Thread(() =>
            {
                try
                {
                    byte[] request = new byte[3 + FileRequest.EncodedSize];
                    far.ReadExactly(request);
                    byte[] answer = new byte[200_000];
                    new Random(kind).NextBytes(answer);
                    if (kind >= 2)
                    {
                        // Début correct, puis taille de bloc démesurée (2) ou plus de données que la taille annoncée (3).
                        answer[0] = (byte)LaneOp.FileBegin;
                        new FileHeader(FileRequest.Read(request.AsSpan(3)).FileId, 100_000, 0, 0, 0, 0).Write(answer.AsSpan(1));
                        int at = 1 + FileHeader.EncodedSize;
                        for (int i = 0; i < 3; i++)
                        {
                            answer[at] = (byte)LaneOp.Data;
                            BitConverter.TryWriteBytes(answer.AsSpan(at + 1), kind == 2 ? int.MaxValue : 50_000);
                            at += 5 + 50_000;
                        }
                    }
                    far.Write(answer);
                    far.Flush();
                    Thread.Sleep(20);
                }
                catch (IOException) { }
                far.Dispose();
            }) { IsBackground = true }.Start();
            return near;
        }

        public void SetTarget(int lanes) { }
    }
}

public class SmallPartsTests
{
    [Fact]
    public void Ajuste_le_nombre_de_flux_au_debit()
    {
        // Disque rapide : chaque flux de plus apporte du débit.
        var fast = new LaneTuner(2, 4);
        for (int i = 0; i < 20; i++) fast.Sample(100 * fast.Current);
        Assert.Equal(4, fast.Current);

        // Vieux disque : un flux de plus n'apporte rien, on revient à 2.
        var slow = new LaneTuner(2, 4);
        var seen = new List<int>();
        for (int i = 0; i < 40; i++) seen.Add(slow.Sample(100));
        Assert.All(seen, n => Assert.InRange(n, 2, 3));
        Assert.True(seen.Count(n => n == 2) > 30);
    }

    [Fact]
    public void Le_journal_garde_tout_apres_reouverture()
    {
        using var area = new TestArea();
        string file = Path.Combine(area.Root, "j.db");
        string tag;
        using (var journal = TransferJournal.Create(file))
        {
            tag = journal.SessionTag;
            journal.SaveRoots([new TransferRoot(1, RootKind.Documents, "Documents", @"C:\Users\x\Documents", 2, 30)]);
            journal.SaveDestination(1, @"D:\Ancien PC\Documents");
            journal.AddFiles([new ManifestFile(1, 1, "a 🎄.txt", 10, 1, 2, 3), new ManifestFile(2, 1, "b.txt", 20, 1, 2, 3)]);
            journal.AddFiles([new ManifestFile(1, 1, "a 🎄.txt", 10, 1, 2, 3)]); // Renvoi après coupure : pas de doublon.
            var entry = journal.Find(2)!;
            entry.Validated = 8;
            entry.Destination = "b (ancien PC).txt";
            journal.SaveValidated(entry);
            var failed = journal.Find(1)!;
            failed.Attempts = 3;
            journal.SaveFailed(failed, Reason.Locked, "détail");
        }
        using (var journal = TransferJournal.Open(file))
        {
            Assert.Equal(tag, journal.SessionTag);
            Assert.Equal(@"D:\Ancien PC\Documents", journal.ReadDestinations()[1]);
            var entry = journal.Find(2)!;
            Assert.Equal((FileState.InProgress, 8L, "b (ancien PC).txt"), (entry.State, entry.Validated, entry.Destination));
            Assert.Equal((Reason.Locked, "détail"), (journal.ReadFailures()[0].Reason, journal.ReadFailures()[0].Detail));
            var totals = journal.ReadTotals();
            Assert.Equal((2L, 30L, 1L, 8L), (totals.Files, totals.Bytes, totals.FailedFiles, totals.PartialBytes));
            Assert.Equal(1, journal.RetryFailed());
            Assert.Equal(0, journal.ReadTotals().FailedFiles);
        }
    }

    [Fact]
    public void Chaque_raison_a_un_texte_pour_l_utilisateur()
    {
        foreach (var reason in Enum.GetValues<Reason>().Where(r => r != Reason.None))
        {
            Assert.NotEqual("Raison inconnue.", Reasons.Describe(reason));
            Assert.NotEmpty(Reasons.Describe(reason));
        }
    }

    [Fact]
    public void On_ne_peut_ecrire_que_dans_un_fichier_partiel()
    {
        using var area = new TestArea();
        string precious = TestArea.Write(area.Root, "précieux.txt", "ne pas toucher");
        var disk = new DestinationFileSystem();
        Assert.Throws<InvalidOperationException>(() => disk.CreatePartial(precious));
        Assert.Throws<InvalidOperationException>(() => disk.OpenPartial(precious));
        Assert.Throws<InvalidOperationException>(() => disk.DeletePartial(precious));
        Assert.Throws<InvalidOperationException>(() => disk.Rename(precious, precious + "2"));
        string partial = TestArea.Write(area.Root, PartialNames.For("abcd", 1), "autre");
        Assert.NotEqual(0, disk.Rename(partial, precious));
        Assert.Equal("ne pas toucher", File.ReadAllText(precious));
    }
}
