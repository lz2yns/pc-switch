using System.Net;
using PcSwitch.App.Services;
using PcSwitch.App.ViewModels;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Report;
using PcSwitch.Core.Software;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.Tests;

/// <summary>Chaque page prise seule : ce qu'elle dit et quels boutons répondent.</summary>
public sealed class AppPagesTests : IDisposable
{
    private const long Go = 1L << 30;
    private readonly TestArea _area = new();
    private readonly AppPc _pc;

    public AppPagesTests() => _pc = new AppPc(_area, "PC-NEUF", new LoopbackNetworkView(0, 0));

    public void Dispose()
    {
        _pc.Dispose();
        _area.Dispose();
    }

    private static string Plain(string? text) => TwoApps.Plain(text);

    /// <summary>Sans texte prévu, un lecteur d'écran lirait « SummaryLine { Kind = Good… » à la place d'une phrase.</summary>
    [Fact]
    public void Chaque_ligne_de_liste_a_un_nom_lisible()
    {
        var lists = typeof(PageViewModel).Assembly.GetTypes().Where(t => t.Namespace == typeof(PageViewModel).Namespace)
            .SelectMany(t => t.GetProperties()).Where(p => p.DeclaringType != typeof(FoundPc)) // Ses chemins réseau ne sont pas affichés.
            .Select(p => p.PropertyType)
            .Where(t => t.IsGenericType && t.IsAssignableTo(typeof(System.Collections.IEnumerable)))
            .Select(t => t.GetGenericArguments()[0]).Where(t => t.IsClass && t != typeof(string)).Distinct().ToList();
        Assert.True(lists.Count >= 8, $"{lists.Count} listes trouvées");
        var unreadable = lists.Where(t => t.GetMethod("ToString", Type.EmptyTypes) is not { } method || method.DeclaringType != t
            || method.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false));
        Assert.Empty(unreadable.Select(t => t.Name));
        Assert.Equal("3 fichiers copiés. Vérifiés.", new SummaryLine(LineKind.Good, "3", "fichiers copiés", "Vérifiés.").ToString());
    }

    [Theory]
    [InlineData("192.168.1.23", "192.168.1.23", 47812)]
    [InlineData("  192.168.1.23 ", "192.168.1.23", 47812)]
    [InlineData("192,168,1,23", "192.168.1.23", 47812)]
    [InlineData("192. 168. 1. 23", "192.168.1.23", 47812)]
    [InlineData("192.168.1.23:5000", "192.168.1.23", 5000)]
    [InlineData("169.254.007.008", "169.254.7.8", 47812)]
    [InlineData("192.168.1", null, 0)]
    [InlineData("192.168.1.", null, 0)]
    [InlineData("192.168.1.300", null, 0)]
    [InlineData("192.168.1.23:0", null, 0)]
    [InlineData("192.168.1.23:70000", null, 0)]
    [InlineData("192.168.1.23:1:2", null, 0)]
    [InlineData("1234", null, 0)]
    [InlineData("pc-de-papa", null, 0)]
    [InlineData("0x7f.0.0.1", null, 0)]
    [InlineData("", null, 0)]
    public void Adresse_recopiée_à_la_main(string typed, string? expected, int port)
    {
        bool read = PairOldViewModel.TryReadAddress(typed, 47812, out var address, out int found);
        Assert.Equal(expected is not null, read);
        if (expected is not null) Assert.Equal((IPAddress.Parse(expected), port), (address, found));
    }

    [Theory]
    [InlineData(20, "moins d'une minute")]
    [InlineData(37 * 60, "37 min")]
    [InlineData(2 * 3600 + 21 * 60, "2 h 20")]
    [InlineData(26 * 3600, "26 h")]
    [InlineData(80 * 3600, "3 jours")]
    public void Durées_courtes(int seconds, string expected) => Assert.Equal(expected, Plain(Fr.ShortDuration(TimeSpan.FromSeconds(seconds))));

    // ---- Transfert ----

    private sealed class Side : ITransferSide
    {
        public TransferPhase Phase { get; set; } = TransferPhase.Copying;
        public TransferSnapshot Progress { get; set; } = new()
        {
            Files = 122_795, Bytes = 289 * Go, DoneFiles = 61_000, DoneBytes = 144 * Go, BytesPerSecond = 104_857_600, SecondsLeft = 1480, CurrentFile = @"Vidéos\Été 2019\plage.mp4",
        };
        public bool IsConnected { get; set; } = true;
        public LinkKind Link { get; set; } = LinkKind.Ethernet;
        public bool NeedsNewCode { get; set; }
        public bool CanCommand => IsConnected;
        public int Pauses, Resumes;
        public void Pause() => Pauses++;
        public void Resume() => Resumes++;
    }

    private TransferViewModel Transfer(Side side, out BandViewModel band)
    {
        var shown = new BandViewModel();
        band = shown;
        return _pc.Ui.Get(() => new TransferViewModel(_pc.CreateEnvironment(), side, shown, PcRole.Old, new PcSwitch.App.Mvvm.RelayCommand(() => { })));
    }

    [Fact]
    public void Le_transfert_dit_où_il_en_est()
    {
        var side = new Side();
        using var page = Transfer(side, out var band);
        Assert.Equal("Transfert en cours", page.Title);
        Assert.Equal("144 Go copiés sur 289 Go", Plain(page.CopiedText));
        Assert.Equal("61 000 sur 122 795 fichiers", Plain(page.FilesText));
        Assert.Equal("100 Mo/s", Plain(page.SpeedText));
        Assert.Equal("Encore environ 25 minutes", Plain(page.TimeLeftText));
        Assert.Equal(("plage.mp4", @"Vidéos\Été 2019"), (page.CurrentName, page.CurrentFolder));
        Assert.True(band.IsMoving && band.Fraction is > 0.49 and < 0.5);
        Assert.Null(page.TroubleText);
        Assert.Null(page.CableText);
        Assert.True(page.PauseCommand.CanExecute(null) && page.ShowsPause);
        _pc.Ui.Run(() => page.PauseCommand.Execute(null));
        Assert.Equal(1, side.Pauses);

        side.Link = LinkKind.WiFi;
        side.Progress = side.Progress with { FailedFiles = 2, SecondsLeft = 30 };
        _pc.Ui.Run(page.Refresh);
        Assert.Equal("2 fichiers n'ont pas pu être copiés pour l'instant. Vous pourrez réessayer à la fin.", Plain(page.TroubleText));
        Assert.StartsWith("Vous êtes en Wi-Fi.", page.CableText);
        Assert.Equal("Plus que quelques instants", page.TimeLeftText);
    }

    [Theory]
    [InlineData(TransferPhase.Paused, "Transfert en pause")]
    [InlineData(TransferPhase.DiskFull, "Le disque du nouveau PC est plein")]
    [InlineData(TransferPhase.DestinationLost, "Un disque du nouveau PC ne répond plus")]
    public void Arrêté_en_attendant_l_utilisateur(TransferPhase phase, string title)
    {
        var side = new Side { Phase = phase };
        using var page = Transfer(side, out var band);
        Assert.Equal(title, page.Title);
        Assert.StartsWith("Rien n'est perdu.", page.Lead);
        Assert.True(page.IsPaused && !page.ShowsPause && !band.IsMoving);
        Assert.Equal(("", "", ""), (page.TimeLeftText, page.SpeedText, page.CurrentName));
        Assert.Equal("144 Go copiés sur 289 Go", Plain(page.CopiedText));
        Assert.False(page.PauseCommand.CanExecute(null));
        _pc.Ui.Run(() => page.ResumeCommand.Execute(null));
        Assert.Equal(1, side.Resumes);
    }

    [Fact]
    public void Après_une_coupure_de_courant_la_vérification_montre_son_avancement()
    {
        var side = new Side { Phase = TransferPhase.Checking };
        using var page = Transfer(side, out _);
        Assert.Equal("PC Switch vérifie ce qui a déjà été copié, puis continue.", page.Lead);
        side.Progress = side.Progress with { CheckedFiles = 1200, FilesToCheck = 50000 };
        _pc.Ui.Run(page.Refresh);
        Assert.Equal("PC Switch vérifie ce qui a déjà été copié, puis continue : 1 200 sur 50 000 fichiers.", Plain(page.Lead));
    }

    [Fact]
    public void Liaison_coupée_l_ancien_PC_ne_promet_rien()
    {
        var side = new Side { IsConnected = false };
        using var page = Transfer(side, out var band);
        Assert.Equal("La liaison est coupée", page.Title);
        Assert.Contains("reprendra tout seul", page.Lead);
        Assert.False(page.PauseCommand.CanExecute(null) || page.ResumeCommand.CanExecute(null) || band.IsMoving);
        Assert.Equal("", page.TimeLeftText);

        // Une coupure courte n'inquiète pas ; si elle dure, la page dit quoi vérifier, ou qu'il faut refaire l'association.
        Assert.Null(page.HelpText);
        _pc.Now += 13_000;
        _pc.Ui.Run(page.Refresh);
        Assert.StartsWith("Vérifiez que l'autre PC est allumé et ne dort pas", page.HelpText);
        side.NeedsNewCode = true;
        _pc.Ui.Run(page.Refresh);
        Assert.StartsWith("Le nouveau PC affiche un nouveau code", page.HelpText);
        Assert.Equal("L'association est à refaire", page.Title);
        Assert.DoesNotContain("tout seul", page.Lead); // Ne pas promettre un retour qui n'aura pas lieu.
        side.IsConnected = true;
        _pc.Ui.Run(page.Refresh);
        Assert.Null(page.HelpText);
    }

    [Fact]
    public void Une_mise_en_veille_est_expliquée_après_coup()
    {
        var side = new Side();
        using var page = Transfer(side, out _);
        _pc.Sleep.Look();
        _pc.Now += 2_000;
        _pc.Sleep.Look();
        _pc.Ui.Run(page.Refresh);
        Assert.Null(page.SleptText);
        _pc.Now += 12 * 60_000;
        _pc.Sleep.Look();
        _pc.Ui.Run(page.Refresh);
        Assert.StartsWith("Ce PC s'est endormi pendant 12 minutes, et la liaison s'est coupée.", Plain(page.SleptText));
        side.Phase = TransferPhase.Paused; // En pause, il a le droit de dormir.
        _pc.Ui.Run(page.Refresh);
        Assert.Null(page.SleptText);
        side.Phase = TransferPhase.Copying;
        _pc.Now += 11 * 60_000;
        _pc.Ui.Run(page.Refresh);
        Assert.Null(page.SleptText);
    }

    [Fact]
    public void La_préparation_n_affiche_pas_de_chiffres_trompeurs()
    {
        using var page = Transfer(new Side { Phase = TransferPhase.ReceivingList, Progress = new TransferSnapshot { Files = 400, DoneFiles = 400 } }, out var band);
        Assert.Equal("Préparation du transfert", page.Title);
        Assert.False(page.HasFigures);
        Assert.Equal(("", "", 0d), (page.CopiedText, page.FilesText, band.Fraction));
    }

    // ---- Bilan ----

    private SummaryViewModel Summary(PcRole role, TransferSnapshot progress, TransferResults? results = null, bool completed = true, Action? retry = null) =>
        _pc.Ui.Get(() => new SummaryViewModel(_pc.CreateEnvironment(), role, results, progress, completed, retry, () => Task.CompletedTask));

    [Fact]
    public void Le_bilan_ne_dit_tout_que_si_c_est_vrai()
    {
        var all = new TransferSnapshot { Files = 10, DoneFiles = 10, CopiedFiles = 10, CopiedBytes = 5 * Go };
        var fine = Summary(PcRole.Old, all, retry: () => { });
        Assert.Equal(("C'est terminé", "Tout ce que vous avez choisi a été copié, puis vérifié."), (fine.Title, fine.Lead));
        Assert.False(fine.CanRetry || fine.RetryIsOver || fine.IsReportMissing);

        var online = Summary(PcRole.Old, all with { OnlineOnlyFiles = 3 });
        Assert.Equal("Tout ce qui se trouvait vraiment sur l'ancien PC a été copié, puis vérifié.", online.Lead);
        Assert.Contains(online.Lines, l => l is { Figure: "3", Label: "fichiers restés en ligne", Kind: LineKind.Neutral });

        var unreadable = Summary(PcRole.Old, all with { UnreadableItems = 2, FailedFiles = 1, CopiedFiles = 9 }, retry: () => { });
        Assert.Equal(("Terminé, sauf 3 éléments", "Tout le reste a été copié, puis vérifié."), (Plain(unreadable.Title), unreadable.Lead));
        Assert.True(unreadable.CanRetry);

        // Rien à redemander si seuls des dossiers illisibles manquent.
        Assert.False(Summary(PcRole.Old, all with { UnreadableItems = 2 }, retry: () => { }).CanRetry);

        var stopped = Summary(PcRole.New, new TransferSnapshot { Files = 10, DoneFiles = 4, CopiedFiles = 4, CopiedBytes = Go }, completed: false);
        Assert.Equal("Transfert arrêté", stopped.Title);
        Assert.Contains(stopped.Lines, l => l is { Figure: "6", Label: "pas encore copiés", Kind: LineKind.Bad });
        Assert.True(stopped.IsReportMissing);
    }

    [Fact]
    public void Réessayer_demande_que_l_autre_PC_soit_là()
    {
        int asked = 0;
        var page = Summary(PcRole.Old, new TransferSnapshot { Files = 10, DoneFiles = 10, CopiedFiles = 9, FailedFiles = 1 }, retry: () => asked++);
        page.IsReachable = false;
        Assert.True(page.IsOutOfReach && page.CanRetry && !page.RetryCommand.CanExecute(null));
        page.RetryCommand.Execute(null);
        page.IsReachable = true;
        page.RetryCommand.Execute(null);
        Assert.Equal(1, asked);
        page.PeerIsGone();
        Assert.True(page.RetryIsOver && !page.CanRetry && !page.IsOutOfReach);
    }

    [Fact]
    public void Un_rapport_impossible_à_enregistrer_se_dit()
    {
        var results = new TransferResults { Balance = new Balance(1, 1, 0, 0, 0, 0, 0), Failures = [], Places = [], RenamedFiles = 0, ReportFile = null, UnsavedReport = "bilan"u8.ToArray() };
        var page = Summary(PcRole.New, new TransferSnapshot(), results);
        Assert.StartsWith("Le rapport n'a pas pu être enregistré tout seul.", page.SavedText);
        _pc.Dialogs.ReportFile = Path.Combine(_area.Root, "absent", "rapport.html");
        page.SaveReportCommand.Execute(null);
        Assert.StartsWith("Impossible d'enregistrer à cet endroit.", page.SavedText);
        _pc.Dialogs.ReportFile = Path.Combine(_area.Root, "rapport.html");
        page.SaveReportCommand.Execute(null);
        Assert.Equal("bilan", File.ReadAllText(_pc.Dialogs.ReportFile));
        Assert.StartsWith("Rapport enregistré", page.SavedText);
    }

    // ---- Logiciels ----

    private static readonly SoftwareEntry[] Software =
    [
        new("VLC", "VideoLAN", "3.0", "VideoLAN.VLC"), new("Firefox", "Mozilla", "130", "Mozilla.Firefox"), new("7-Zip", "Igor Pavlov", "24", "7zip.7zip"),
        new("Logiciel de l'imprimante", "HP", null, null), new("Audacity", null, null, "Audacity.Audacity"), new("Jeu de cartes", null, null, null) { StoreFamily = "Editeur.Cartes_8wekyb3d8bbwe" },
    ];

    private readonly Dictionary<string, TaskCompletionSource<InstallResult>> _installing = [];

    /// <summary>La page, une fois passée la recherche de ce qui est déjà installé. Chaque installation attend sa réponse.</summary>
    private SoftwareViewModel SoftwarePage(Action<IReadOnlyList<SoftwareLine>>? done = null, IReadOnlyList<SoftwareEntry>? software = null)
    {
        _pc.Software.Install = s => (_installing[s.WingetId!] = new TaskCompletionSource<InstallResult>()).Task;
        var page = _pc.Ui.Get(() => new SoftwareViewModel(_pc.CreateEnvironment(), software ?? Software, done ?? (_ => { })) { LeaveAfter = TimeSpan.FromMilliseconds(300) });
        TwoPcs.Until(() => !page.IsChecking, "recherche de ce qui est installé");
        return page;
    }

    private void Finish(string id, InstallOutcome outcome, string? code = null)
    {
        TwoPcs.Until(() => _pc.Ui.Get(() => _installing.ContainsKey(id)), id + " commence");
        _pc.Ui.Run(() => _installing[id].SetResult(new InstallResult(outcome, code)));
    }

    [Fact]
    public void Les_logiciels_s_installent_l_un_après_l_autre()
    {
        _pc.Software.Installed = InstalledSoftware.Nothing with { WingetIds = new HashSet<string> { "Mozilla.Firefox" }, NameKeys = new HashSet<string> { SoftwareNames.Key("Logiciel de l'imprimante") } };
        IReadOnlyList<SoftwareLine>? told = null;
        using var page = SoftwarePage(lines => told = lines);
        Assert.Equal(["7-Zip", "Audacity", "Firefox", "VLC"], page.Rows.Select(r => r.Name));
        Assert.Equal("Déjà installé", page.Rows[2].StateText);
        Assert.False(page.Rows[2].CanCheck);
        Assert.Equal([("Jeu de cartes", false, true), ("Logiciel de l'imprimante", true, false)], page.ByHand.Select(r => (r.Name, r.IsInstalled, r.StoreCommand is not null)));
        Assert.Equal(("3 logiciels à installer", "Installer la sélection", "Passer cette étape"), (Plain(page.ProgressText), page.InstallText, page.ContinueText));

        _pc.Ui.Run(() => page.InstallCommand.Execute(null));
        Assert.Equal(["7zip.7zip"], _pc.Software.Asked);
        Assert.True(_pc.KeepsAwake);
        Assert.False(page.ContinueCommand.CanExecute(null) || page.UncheckAllCommand.CanExecute(null));
        Assert.Equal("1 sur 3", page.ProgressText);
        Assert.Equal("En attente", page.Rows[3].StateText);
        Finish("7zip.7zip", InstallOutcome.Installed);
        Finish("Audacity.Audacity", InstallOutcome.Failed, "0x80070643");
        TwoPcs.Until(() => _pc.Software.Asked.Count == 3, "troisième logiciel");

        // « Arrêter » laisse finir celui qui est commencé.
        _pc.Ui.Run(() => page.StopCommand.Execute(null));
        Assert.StartsWith("Arrêt après", page.ProgressText);
        Finish("VideoLAN.VLC", InstallOutcome.InstalledNeedsRestart);
        TwoPcs.Until(() => !page.IsInstalling && !_pc.KeepsAwake, "fin des installations");
        Assert.Equal(("Réessayer les échecs", "Voir le bilan"), (page.InstallText, page.ContinueText));
        _pc.Ui.Run(() => page.ContinueCommand.Execute(null));
        Assert.Equal(6, told!.Count);
        Assert.Contains(told, l => l.Name == "Audacity" && l.Outcome.Contains("0x80070643") && l.NeedsAttention);
        Assert.Contains(told, l => l is { Name: "Jeu de cartes", Outcome: "À installer vous-même", NeedsAttention: true });
        Assert.Contains(told, l => l is { Name: "Logiciel de l'imprimante", Outcome: "Déjà installé", NeedsAttention: false });
        Assert.False(page.ContinueCommand.CanExecute(null)); // Un double clic ne passe pas deux fois.
    }

    [Fact]
    public void Un_installateur_bloqué_n_enferme_pas_l_utilisateur()
    {
        using var page = SoftwarePage();
        _pc.Ui.Run(() => page.InstallCommand.Execute(null));
        TwoPcs.Until(() => _pc.Software.Asked.Count == 1, "première installation");
        _pc.Ui.Run(() => page.StopCommand.Execute(null));
        // Tout de suite, un second clic ne fait rien : le premier logiciel a une chance de finir.
        Assert.False(_pc.Ui.Get(() => page.StopCommand.CanExecute(null)));
        Assert.Equal("Ne plus attendre", page.StopText);
        TwoPcs.Until(() => _pc.Ui.Get(() => page.StopCommand.CanExecute(null)), "on peut cesser d'attendre");
        _pc.Ui.Run(() => page.StopCommand.Execute(null));
        TwoPcs.Until(() => !page.IsInstalling, "retour à la page");
        Assert.Equal(("Installation laissée en cours", InstallState.Failed), (page.Rows[0].StateText, page.Rows[0].State));
        Assert.All(page.Rows.Skip(1), r => Assert.True(r is { State: InstallState.Idle, IsChecked: true, CanCheck: true }));
        Assert.Single(_pc.Software.Asked);
        Assert.True(page.ContinueCommand.CanExecute(null) && page.InstallCommand.CanExecute(null));
    }

    [Fact]
    public void Sans_le_composant_de_Windows_la_page_reste_utile()
    {
        _pc.Software.Available = false;
        IReadOnlyList<SoftwareLine>? told = null;
        using var page = SoftwarePage(lines => told = lines);
        Assert.True(page.NeedsInstaller);
        Assert.False(page.IsAvailable || page.CanInstall || page.InstallCommand.CanExecute(null));
        Assert.All(page.Rows, r => Assert.False(r.IsChecked || r.CanCheck));
        _pc.Ui.Run(() => page.OpenStoreCommand.Execute(null));
        _pc.Ui.Run(() => page.ByHand[0].StoreCommand!.Execute(null));
        Assert.Equal(["ms-windows-store://pdp/?productid=9NBLGGH4NNS1", "ms-windows-store://pdp/?PFN=Editeur.Cartes_8wekyb3d8bbwe"], _pc.Dialogs.Opened);

        // Une fois le composant installé, tout redevient possible sans quitter la page.
        _pc.Software.Available = true;
        _pc.Ui.Run(() => page.CheckAgainCommand.Execute(null));
        TwoPcs.Until(() => page.CanInstall && !page.IsChecking, "installation possible");
        Assert.All(page.Rows, r => Assert.True(r.IsChecked && r.CanCheck));
        _pc.Ui.Run(() => page.ContinueCommand.Execute(null));
        Assert.Equal(6, told!.Count);
    }

    [Fact]
    public void Sans_Internet_un_conseil_mais_pas_de_blocage()
    {
        _pc.Software.Internet = false;
        using var page = SoftwarePage();
        TwoPcs.Until(() => page.IsOffline, "absence d'Internet signalée");
        Assert.True(page.InstallCommand.CanExecute(null));
        _pc.Software.Internet = true;
        TwoPcs.Until(() => !page.IsOffline, "Internet revenu", 10);
    }

    [Fact]
    public void Rien_que_PC_Switch_sache_installer()
    {
        _pc.Software.Available = false;
        using var page = SoftwarePage(software: [Software[3]]);
        // Inutile de parler du composant manquant : il ne servirait à rien.
        Assert.False(page.NeedsInstaller || page.HasRows || page.CanInstall);
        Assert.Equal(("Voir le bilan", ""), (page.ContinueText, page.ProgressText));
        Assert.StartsWith("Voici ceux de l'ancien PC. PC Switch ne peut pas", page.Lead);
    }
}
