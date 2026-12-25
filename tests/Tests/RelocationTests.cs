using PcSwitch.App.Services;
using PcSwitch.App.ViewModels;
using PcSwitch.Core.Platform;
using PcSwitch.Core.Scan;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.Tests;

/// <summary>PC Switch ouvert depuis une clé USB : il se pose sur le Bureau avant de commencer.</summary>
public sealed class RelocationTests : IDisposable
{
    private readonly TestArea _area = new();
    private readonly string _program, _desktop;

    public RelocationTests()
    {
        _program = TestArea.Write(_area.Folder("clé"), "PC Switch (téléchargé).exe", TestArea.Random(7, 300_000));
        _desktop = _area.Folder("Bureau");
    }

    public void Dispose() => _area.Dispose();

    private Relocation Create(ProgramPlace place = ProgramPlace.Removable) => new(_program, place, () => _desktop);
    private string[] OnDesktop => [.. Directory.GetFiles(_desktop).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task La_copie_est_identique_et_ne_se_fait_qu_une_fois()
    {
        using (var first = Create())
        {
            Assert.Null(first.Copy);
            await first.CopyAsync();
            Assert.Equal(Path.Combine(_desktop, "PC Switch.exe"), first.Copy);
        }
        Assert.Equal(File.ReadAllBytes(_program), File.ReadAllBytes(Path.Combine(_desktop, "PC Switch.exe")));
        using var second = Create();
        await second.CopyAsync();
        Assert.Equal(Path.Combine(_desktop, "PC Switch.exe"), second.Copy);
        Assert.Equal(["PC Switch.exe"], OnDesktop);
    }

    [Fact]
    public async Task Un_autre_fichier_du_meme_nom_n_est_jamais_remplace()
    {
        File.WriteAllText(Path.Combine(_desktop, "PC Switch.exe"), "autre version");
        Directory.CreateDirectory(Path.Combine(_desktop, "PC Switch (2).exe"));
        using var relocation = Create();
        await relocation.CopyAsync();
        Assert.Equal(Path.Combine(_desktop, "PC Switch (3).exe"), relocation.Copy);
        Assert.Equal("autre version", File.ReadAllText(Path.Combine(_desktop, "PC Switch.exe")));
        Assert.Equal(["PC Switch (3).exe", "PC Switch.exe"], OnDesktop);
    }

    [Fact]
    public async Task Une_copie_ratee_ou_abandonnee_ne_laisse_rien()
    {
        using (var gone = new Relocation(Path.Combine(_area.Root, "clé retirée", "PC Switch.exe"), ProgramPlace.Removable, () => _desktop))
        {
            await Assert.ThrowsAnyAsync<IOException>(gone.CopyAsync);
            Assert.Null(gone.Copy);
        }
        Assert.Empty(OnDesktop);

        // Fenêtre fermée au milieu : la fin du programme attend la copie, puis l'efface.
        using var asked = new ManualResetEventSlim();
        using var closed = new ManualResetEventSlim();
        var relocation = new Relocation(_program, ProgramPlace.Removable, () => { asked.Set(); closed.Wait(); return _desktop; });
        var copying = relocation.CopyAsync();
        asked.Wait();
        var closing = Task.Run(relocation.Dispose);
        await Task.Delay(50);
        closed.Set();
        await closing;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copying);
        Assert.Null(relocation.Copy);
        Assert.Empty(OnDesktop);
    }

    [Fact]
    public void Un_programme_deja_sur_ce_PC_ne_pose_pas_de_question()
    {
        Assert.Equal(ProgramPlace.ThisPc, Relocation.PlaceOf(Path.Combine(Environment.SystemDirectory, "PC Switch.exe")));
        Assert.Equal(ProgramPlace.ThisPc, Relocation.PlaceOf(Path.Combine(Path.GetTempPath(), "PC Switch.exe")));
        Assert.Equal(ProgramPlace.Network, Relocation.PlaceOf(@"\\pc-de-papa\partage\PC Switch.exe"));
    }

    // ---- À l'écran ----

    private sealed class FakeRelocation : IRelocation
    {
        public Exception? Fail { get; set; }
        public int Copies { get; private set; }
        public ProgramPlace Place { get; init; } = ProgramPlace.Removable;

        public Task CopyAsync()
        {
            Copies++;
            return Fail is null ? Task.CompletedTask : Task.FromException(Fail);
        }
    }

    [Fact]
    public void Copier_ferme_ce_programme_et_laisse_la_place_a_la_copie()
    {
        var relocation = new FakeRelocation { Fail = new IOException("plein", unchecked((int)0x80070070)) };
        using var pc = new AppPc(_area, "PC-CLE", new LoopbackNetworkView(0, 0)) { Relocation = relocation };
        pc.Open();
        pc.See<FromKeyViewModel>("question");
        Assert.False(pc.Ui.Get(() => pc.Main.IsBandVisible));

        // Un échec s'explique, et on peut réessayer.
        pc.Click<FromKeyViewModel>(p => p.CopyCommand);
        var page = pc.See<FromKeyViewModel>("échec expliqué", p => p.Problem is not null);
        Assert.StartsWith("Il n'y a plus assez de place sur ce PC.", page.Problem);
        relocation.Fail = new UnauthorizedAccessException();
        pc.Click<FromKeyViewModel>(p => p.CopyCommand);
        pc.See<FromKeyViewModel>("autre échec", p => p.Problem?.StartsWith("La copie n'a pas réussi.", StringComparison.Ordinal) == true);
        Assert.False(pc.IsClosed);

        relocation.Fail = null;
        pc.Click<FromKeyViewModel>(p => p.CopyCommand);
        TwoPcs.Until(() => pc.IsClosed, "fermeture");
        Assert.Equal(3, relocation.Copies);
    }

    [Fact]
    public void Continuer_sans_copier_rappelle_de_laisser_la_cle()
    {
        using var pc = new AppPc(_area, "PC-CLE", new LoopbackNetworkView(0, 0)) { Relocation = new FakeRelocation() };
        // Un transfert à reprendre attend : la question passe d'abord.
        pc.Open();
        pc.Click<FromKeyViewModel>(p => p.StayCommand);
        var welcome = pc.See<WelcomeViewModel>("accueil");
        Assert.Contains("clé USB", welcome.KeepKey);
        Assert.False(welcome.CanRemoveKey);
        pc.Ui.Run(() => pc.Main.ChooseRole(PcRole.Old));
        pc.See<PairOldViewModel>("association");
        pc.Ui.Run(pc.Main.GoHome);
        Assert.NotNull(pc.See<WelcomeViewModel>("accueil").KeepKey);
    }

    [Fact]
    public void Une_fois_copie_la_cle_peut_partir()
    {
        using var pc = new AppPc(_area, "PC-CLE", new LoopbackNetworkView(0, 0)) { Relocation = new FakeRelocation { Place = ProgramPlace.ThisPc }, JustCopied = true };
        pc.Open(PcRole.Old);
        pc.See<PairOldViewModel>("association");
        pc.Ui.Run(pc.Main.GoHome);
        Assert.False(pc.See<WelcomeViewModel>("accueil").CanRemoveKey); // Dit une seule fois.
        using var other = new AppPc(_area, "PC-CLE-2", new LoopbackNetworkView(0, 0)) { JustCopied = true };
        other.Open();
        Assert.True(other.See<WelcomeViewModel>("accueil").CanRemoveKey);
        Assert.Null(other.See<WelcomeViewModel>("accueil").KeepKey);
    }

    [Fact]
    public void Un_transfert_a_reprendre_attend_la_reponse()
    {
        using var two = new TwoApps();
        two.Fill(smallFiles: 20, largeMb: 1);
        two.Pair();
        two.New.EndProgram();
        two.New.Relocation = new FakeRelocation();
        two.New.Open();
        two.New.See<FromKeyViewModel>("question d'abord");
        two.New.Click<FromKeyViewModel>(p => p.StayCommand);
        two.New.See<WaitViewModel>("reprise", p => p.IsConnected);
    }
}
