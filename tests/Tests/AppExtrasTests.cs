using PcSwitch.App.ViewModels;
using PcSwitch.Core;
using PcSwitch.Core.Report;
using PcSwitch.Core.Scan;
using PcSwitch.Core.Software;
using PcSwitch.TestHost;

namespace PcSwitch.Tests;

/// <summary>Un ancien PC avec des favoris, des jeux Steam, un fond d'écran et des logiciels. Rien n'est lu ni changé sur le vrai PC.</summary>
public abstract class AppExtrasBase : AppFlowBase
{
    private const string Bookmarks = """{ "roots": { "bookmark_bar": { "children": [ { "name": "Tarte", "type": "url", "url": "https://tarte.example/" }, { "name": "Bus", "type": "url", "url": "https://bus.example/" } ], "type": "folder" } } }""";

    protected static readonly SoftwareEntry Vlc = new("VLC", "VideoLAN", "3.0", "VideoLAN.VLC"), Printer = new("Logiciel de l'imprimante", "HP", null, null);

    private protected static string Library(AppPc pc) => Path.Combine(pc.SteamFolder, "steamapps");

    private protected static void InstallSteam(AppPc pc)
    {
        Directory.CreateDirectory(Library(pc));
        FakeSteam.Libraries(pc.SteamFolder, pc.SteamFolder);
    }

    private protected static string AddBookmarks(AppPc pc)
    {
        Directory.CreateDirectory(Path.Combine(pc.Profile, @"AppData\Roaming"));
        return TestArea.Write(pc.Profile, @"AppData\Local\Google\Chrome\User Data\Default\Bookmarks", Bookmarks);
    }

    private protected static ChoiceRow Row(ChooseViewModel choose, string title) => choose.Groups.SelectMany(g => g.Rows).First(r => r.Title == title);

    /// <summary>Lit la page sur son propre fil, comme le ferait l'affichage.</summary>
    private protected static T Look<T>(AppPc pc, Func<T> read) => pc.Ui.Get(read);
}

public class AppEverythingTests : AppExtrasBase
{
    [Fact]
    public void Favoris_jeu_fond_et_logiciels_du_choix_au_bilan()
    {
        using var two = new TwoApps();
        two.Fill(10, 1);
        string bookmarks = AddBookmarks(two.Old);
        TestArea.Write(two.Old.Profile, "fond.png", Convert.FromHexString("89504E470D0A1A0A00"));
        InstallSteam(two.Old);
        InstallSteam(two.New);
        FakeSteam.Game(Library(two.Old), 10, "Zeste", "Zeste", "jeu.exe", @"data\niveau.pak");
        two.Old.Software.Entries = [Vlc, Printer];
        var (profile, steam) = (FolderSnapshot.Take(two.Old.Profile), FolderSnapshot.Take(two.Old.SteamFolder));

        // Un navigateur ouvert retient ses favoris : c'est dit, puis réessayé tout seul.
        ChooseViewModel choose;
        using (new FileStream(bookmarks, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            choose = two.Pair();
            Assert.Equal("Favoris de Chrome : fermez ce navigateur, PC Switch réessaiera tout seul.", Plain(Look(two.Old, () => Row(choose, "Favoris des navigateurs").Note)));
        }
        two.Old.See<ChooseViewModel>("favoris relus", p => Row(p, "Favoris des navigateurs") is { Note: null, IsReady: true });
        Assert.Equal([("Favoris des navigateurs", "2 favoris"), ("Fond d'écran", "1 image"), ("Liste des logiciels à réinstaller", "2 logiciels")],
            Look(two.Old, () => choose.Groups[3].Rows.Select(r => (r.Title, Plain(r.SizeText))).ToArray()));
        Assert.Equal("Zeste", Assert.Single(Look(two.Old, () => choose.Groups[2].Rows.Where(r => r.IsTaken).ToList())).Title);
        two.Old.Click<ChooseViewModel>(p => p.PasswordsCommand);
        Assert.Null(two.Old.Answer(yes: true).No); // Une explication, pas une question.
        two.Old.See<ChooseViewModel>("prêt", p => p.StartCommand.CanExecute(null));
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);

        // La page des logiciels vient avant le bilan ; le fond d'écran est déjà en place.
        two.New.See<SoftwareViewModel>("logiciels", p => !p.IsChecking);
        Assert.Equal(Path.Combine(two.CommonFolder, "Fond d'écran", "fond.png"), two.New.Wallpaper.Applied);
        TwoPcs.Until(() => two.New.ReopensAfterRestart && !two.New.KeepsAwake && !two.New.Firewall.KeptForResume, "état de la page des logiciels");
        Assert.Equal("C'est terminé", two.Old.See<SummaryViewModel>("bilan de l'ancien PC").Title);
        two.New.Click<SoftwareViewModel>(p => p.InstallCommand);
        two.New.See<SoftwareViewModel>("installé", p => !p.IsInstalling && p.Rows[0].State == InstallState.Done);
        Assert.Equal([Vlc.WingetId], two.New.Software.Asked);
        two.New.Click<SoftwareViewModel>(p => p.ContinueCommand);

        var summary = two.New.See<SummaryViewModel>("bilan du nouveau PC");
        Assert.Equal("C'est terminé", summary.Title);
        Assert.Equal([RootKind.Bookmarks, RootKind.Folder, RootKind.SteamGame, RootKind.Software], summary.NextSteps.Select(s => s.Kind));
        Assert.StartsWith("Ouvrez Steam et connectez-vous : vos jeux y sont déjà installés.", Plain(summary.NextSteps[2].Text));
        Assert.StartsWith("1 logiciel n'est pas installé sur ce PC.", Plain(summary.NextSteps[3].Text));
        string report = File.ReadAllText(Assert.Single(two.Reports));
        Assert.Matches(@"VLC</td><td[^>]*>Install", report);
        Assert.Contains("À installer vous-même", System.Net.WebUtility.HtmlDecode(report));
        Assert.Contains("Ce qu'il vous reste à faire", System.Net.WebUtility.HtmlDecode(report));

        two.AssertIdentical();
        Assert.Contains("tarte.example", File.ReadAllText(Path.Combine(two.CommonFolder, "Favoris des navigateurs", "Favoris de Chrome.html")));
        Assert.Contains("Logiciel de l&#39;imprimante", File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(two.CommonFolder, "Liste des logiciels")))));
        foreach (string file in new[] { "appmanifest_10.acf", @"common\Zeste\jeu.exe", @"common\Zeste\data\niveau.pak" })
            Assert.Equal(File.ReadAllBytes(Path.Combine(Library(two.Old), file)), File.ReadAllBytes(Path.Combine(Library(two.New), file)));
        Assert.Empty(profile.Differences(FolderSnapshot.Take(two.Old.Profile)));
        Assert.Empty(steam.Differences(FolderSnapshot.Take(two.Old.SteamFolder)));

        two.New.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.New);
        two.Old.See<EndViewModel>("fin sur l'ancien PC");
        two.Old.Click<EndViewModel>(p => p.CloseCommand);
        AssertCleanEnd(two.Old);
    }
}

public class AppSteamOpenTests : AppExtrasBase
{
    [Fact]
    public void Steam_doit_être_fermé_sur_les_deux_PC()
    {
        using var two = new TwoApps();
        two.Fill(400, 40, heavy: true);
        InstallSteam(two.Old);
        InstallSteam(two.New);
        FakeSteam.Game(Library(two.Old), 10, "Zeste", "Zeste", "jeu.exe");
        two.Old.Steam.IsRunning = true;
        var choose = two.Pair();
        two.Old.See<ChooseViewModel>("Steam ouvert ici", p => p is { CanCloseSteam: true, SteamText: { } text } && text.StartsWith("Steam est ouvert sur ce PC.") && !p.StartCommand.CanExecute(null));

        // Sans jeu coché, Steam ne gêne pas.
        two.Old.Ui.Run(() =>
        {
            Row(choose, "Zeste").IsChecked = false;
            Assert.True(choose.SteamText is null && choose.StartCommand.CanExecute(null));
            Row(choose, "Zeste").IsChecked = true;
            Assert.False(choose.StartCommand.CanExecute(null));
        });
        two.Old.Click<ChooseViewModel>(p => p.Steam!.CloseCommand);
        two.Old.See<ChooseViewModel>("Steam fermé", p => p.SteamText is null && p.StartCommand.CanExecute(null));

        two.New.Steam.IsRunning = true;
        two.Old.See<ChooseViewModel>("Steam ouvert là-bas", p => p is { CanCloseSteam: false, SteamText: { } text } && text.StartsWith("Steam est ouvert sur le nouveau PC."));
        Assert.StartsWith("Steam est ouvert sur ce PC.", two.New.See<WaitViewModel>("prévenu aussi", p => p.SteamIsOpen).Steam.Text);
        two.New.Click<WaitViewModel>(p => p.Steam.CloseCommand);
        two.Old.See<ChooseViewModel>("Steam fermé partout", p => p.StartCommand.CanExecute(null));

        // Il s'ouvre juste avant le clic : le nouveau PC refuse, rien n'est perdu.
        two.New.Steam.IsRunning = true;
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        two.Old.See<ChooseViewModel>("refus expliqué", p => p.Problem is { } text && text.Contains("Steam vient de s'ouvrir"));
        two.New.Steam.IsRunning = false;
        two.Old.Click<ChooseViewModel>(p => p.RetryCommand);
        two.Old.See<ChooseViewModel>("on peut recommencer", p => p.StartCommand.CanExecute(null));
        two.StartAndSeeMoving();

        // Et pendant la copie : un avertissement, mais rien ne s'arrête.
        two.New.Click<TransferViewModel>(p => p.PauseCommand);
        two.New.See<TransferViewModel>("pause", p => p.IsPaused);
        two.New.Steam.IsRunning = true;
        Assert.Contains("Laissez-le fermé", two.New.See<TransferViewModel>("avertissement", p => p.Steam!.Text is not null).Steam!.Text);
        two.New.Click<TransferViewModel>(p => p.Steam!.CloseCommand);
        two.New.See<TransferViewModel>("Steam fermé", p => p.Steam!.Text is null);
        two.New.Click<TransferViewModel>(p => p.ResumeCommand);
        two.SeeSummaries();
        Assert.True(File.Exists(Path.Combine(Library(two.New), "appmanifest_10.acf")));
    }
}

public class AppSteamMissingTests : AppExtrasBase
{
    [Fact]
    public void Steam_absent_puis_installé_et_jeu_déjà_là()
    {
        using var two = new TwoApps();
        two.Fill(5, 1);
        InstallSteam(two.Old);
        string[] names = ["Alpha", "Bravo", "Charlie", "Delta", "Écho"];
        for (int i = 0; i < names.Length; i++) FakeSteam.Game(Library(two.Old), 10 * (i + 1), names[i], names[i], "jeu.exe");
        var choose = two.Pair();
        two.Old.See<ChooseViewModel>("jeux bloqués", p => p.Groups[2].Message is { } text && text.StartsWith("Steam n'est pas installé sur le nouveau PC."));
        Assert.All(Look(two.Old, () => names.Select(n => Row(choose, n)).Select(r => r.IsBlocked && !r.IsChecked && !r.CanCheck).ToArray()), Assert.True);
        Assert.True(Look(two.Old, () => choose.StartCommand.CanExecute(null))); // Le reste peut partir sans attendre.
        two.New.See<WaitViewModel>("conseil", p => p.NeedsSteam && !p.SteamIsOpen);
        two.New.Click<WaitViewModel>(p => p.InstallSteamCommand);
        Assert.Equal("https://store.steampowered.com/about/", Assert.Single(two.New.Dialogs.Opened));

        FakeSteam.Game(Library(two.New), 20, "Bravo", "Bravo", "autre version.exe");
        InstallSteam(two.New);
        two.New.See<WaitViewModel>("Steam vu ici", p => !p.NeedsSteam);
        two.Old.See<ChooseViewModel>("jeux débloqués", p => p.Groups[2].Message is null && Row(p, "Alpha").IsTaken);
        Look(two.Old, () =>
        {
            Assert.Equal((false, true, "Déjà présent sur le nouveau PC."), (Row(choose, "Bravo").IsChecked, Row(choose, "Bravo").CanCheck, Row(choose, "Bravo").Detail));
            var games = choose.Groups[2];
            Assert.Equal("Tout décocher", games.ToggleAllText);
            games.ToggleAllCommand.Execute(null);
            Assert.Equal((0, "Tout cocher"), (games.Rows.Count(r => r.IsChecked), games.ToggleAllText));
            games.ToggleAllCommand.Execute(null);
            Assert.All(names, n => Assert.True(Row(choose, n).IsChecked));
            foreach (string name in new[] { "Bravo", "Charlie" }) Row(choose, name).IsChecked = false;
            return 0;
        });
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        two.SeeSummaries();
        Assert.Equal(["appmanifest_10.acf", "appmanifest_20.acf", "appmanifest_40.acf", "appmanifest_50.acf"], Directory.GetFiles(Library(two.New), "*.acf").Select(Path.GetFileName).Order());
        Assert.Equal(["autre version.exe"], Directory.GetFiles(Path.Combine(Library(two.New), "common", "Bravo")).Select(Path.GetFileName));
        string report = System.Net.WebUtility.HtmlDecode(File.ReadAllText(Assert.Single(two.Reports)));
        Assert.Contains("Ce qui n'était pas coché", report);
        Assert.Contains("Charlie", report);
    }
}

/// <summary>La page des logiciels : on peut la quitter, y revenir, et l'ancien PC n'y est plus nécessaire.</summary>
public class AppSoftwarePageTests : AppExtrasBase
{
    [Fact]
    public void Fermer_sur_la_page_des_logiciels_puis_y_revenir_sans_l_ancien_PC()
    {
        using var two = new TwoApps();
        two.Fill(10, 1);
        two.Old.Software.Entries = [Vlc, Printer];
        two.Pair();
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        two.New.See<SoftwareViewModel>("logiciels", p => !p.IsChecking);
        two.New.ClickClose();
        Assert.Equal("Rester ici", two.New.Answer(yes: false).No);
        Assert.False(two.New.IsClosed);
        two.New.ClickClose();
        two.New.Answer(yes: true);
        TwoPcs.Until(() => two.New.IsClosed, "fermeture");
        two.New.EndProgram();
        Assert.False(two.New.ReopensAfterRestart || two.New.Firewall.IsOpenedByUs);
        string report = Assert.Single(two.Reports); // Déjà enregistré, au cas où l'on ne reviendrait jamais.

        two.Old.See<SummaryViewModel>("bilan de l'ancien PC");
        two.Old.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.Old);

        // Ni autorisation à redonner, ni attente de l'ancien PC, déjà rangé.
        two.New.Open();
        two.New.See<SoftwareViewModel>("logiciels retrouvés", p => !p.IsChecking && p.Rows.Count == 1 && p.ByHand.Count == 1);
        Assert.False(two.New.Firewall.IsOpenedByUs);
        two.New.Click<SoftwareViewModel>(p => p.ContinueCommand);
        var summary = two.New.See<SummaryViewModel>("bilan");
        Assert.Equal("C'est terminé", summary.Title);
        Assert.False(summary.CanRetry);
        Assert.Equal(report, Assert.Single(two.Reports));
        Assert.Contains("Pas installé par PC Switch", System.Net.WebUtility.HtmlDecode(File.ReadAllText(report)));

        // Une fois passée, la page des logiciels ne revient pas, même après une autre fermeture brutale.
        two.New.EndProgram();
        two.New.Open();
        two.New.See<SummaryViewModel>("bilan directement");
        two.New.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.New);
        two.AssertIdentical();
    }

    [Fact]
    public void L_ancien_PC_réessaie_puis_part_pendant_les_logiciels()
    {
        using var two = new TwoApps();
        two.Fill(10, 1);
        string locked = TestArea.Write(two.Old.Folder(KnownFolder.Documents), "archive.pst", "courrier");
        two.Old.Software.Entries = [Vlc];
        var installing = new TaskCompletionSource<InstallResult>();
        two.New.Software.Install = _ => installing.Task;
        two.Pair();
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            two.Old.Click<ChooseViewModel>(p => p.StartCommand);
            Assert.StartsWith("1 fichier n'a pas pu être copié. Laissez l'ancien PC allumé", Plain(two.New.See<SoftwareViewModel>("rappel", p => !p.IsChecking && p.Reminder is not null).Reminder));
            two.Old.See<SummaryViewModel>("bilan de l'ancien PC", p => p.RetryCommand.CanExecute(null));
        }
        two.New.Click<SoftwareViewModel>(p => p.InstallCommand);

        // L'installation en cours n'est pas interrompue par le nouvel essai.
        two.Old.Click<SummaryViewModel>(p => p.RetryCommand);
        two.Old.See<SummaryViewModel>("tout est copié", p => p.Title == "C'est terminé");
        two.New.See<SoftwareViewModel>("rappel retiré, installation toujours en cours", p => p.Reminder is null && p.IsInstalling);
        two.Old.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.Old);
        two.New.ClickClose();
        Assert.StartsWith("Le logiciel en cours finira de s'installer", two.New.Answer(yes: false).Text);
        installing.SetResult(new InstallResult(InstallOutcome.Installed));
        two.New.See<SoftwareViewModel>("installé", p => !p.IsInstalling);
        two.New.Click<SoftwareViewModel>(p => p.ContinueCommand);
        var summary = two.New.See<SummaryViewModel>("bilan");
        Assert.Equal("C'est terminé", summary.Title);
        Assert.DoesNotContain(summary.NextSteps, s => s.Kind == RootKind.Software);
        two.AssertIdentical();
        two.New.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.New);
    }

    [Fact]
    public void Un_dossier_sans_rien_à_copier_figure_quand_même_au_rapport()
    {
        using var two = new TwoApps();
        File.SetAttributes(TestArea.Write(two.Old.Folder(KnownFolder.Documents), @"Travail\nuage.docx", "en ligne"), FileAttributes.Offline);
        var choose = two.Pair();
        Look(two.Old, () =>
        {
            var row = Row(choose, "Documents");
            Assert.Equal(("Rien à copier", true, true), (row.SizeText, row.CanCheck, row.IsTaken));
            return 0;
        });
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        var (onNew, onOld) = two.SeeSummaries();
        Assert.All([onNew, onOld], p => Assert.Contains(p.Lines, l => l is { Figure: "1", Label: "fichier resté en ligne" }));
        Assert.Contains("nuage.docx", File.ReadAllText(Assert.Single(two.Reports)));
        two.New.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.New);
    }
}
