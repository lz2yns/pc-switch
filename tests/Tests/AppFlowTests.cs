using PcSwitch.App.ViewModels;
using PcSwitch.Core;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Scan;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;
using PcSwitch.TestHost;

namespace PcSwitch.Tests;

/// <summary>Le parcours complet, clic après clic, sur les deux applications à la fois. Chaque classe tourne en parallèle des autres.</summary>
public abstract class AppFlowBase
{
    protected const long Go = 1L << 30;

    private protected static void AssertCleanEnd(AppPc pc)
    {
        TwoPcs.Until(() => pc.IsClosed, pc.Name + " se ferme");
        pc.EndProgram();
        Assert.False(pc.KeepsAwake);
        Assert.False(pc.ReopensAfterRestart);
        Assert.False(pc.Firewall.IsOpenedByUs);
        Assert.Empty(Directory.GetFileSystemEntries(pc.Files.Folder));
    }

    protected static string Plain(string? text) => TwoApps.Plain(text);
}

/// <summary>Association entre les deux applications.</summary>
public class AppPairingTests : AppFlowBase
{
    [Fact]
    public void Mauvais_code_puis_refus_puis_accord()
    {
        using var two = new TwoApps();
        two.Fill(5, 1);
        two.ShowCode();
        string code = two.New.See<PairNewViewModel>("code").Code;
        two.TypeCode(code == "123456" ? "654321" : "123456");
        two.Old.See<PairOldViewModel>("code refusé", p => p.IsReady && p.Code == "" && p.Error is { } e && e.Contains("pas le bon"));
        two.New.See<PairNewViewModel>("prévenu aussi", p => p.Notice is { } n && n.Contains("pas le bon"));

        two.TypeCode(code);
        two.New.See<PairNewViewModel>("demande", p => p.IsAsking);
        Assert.Equal("PC-NEUF", two.Old.See<PairOldViewModel>("attente de l'accord", p => p.IsWaiting).PeerName);
        two.New.Click<PairNewViewModel>(p => p.RefuseCommand);
        two.Old.See<PairOldViewModel>("refus expliqué", p => p.Error is { } e && e.Contains("refusée"));

        two.TypeCode(two.New.See<PairNewViewModel>("code toujours affiché", p => !p.IsAsking).Code);
        two.Accept();
        two.Old.See<ChooseViewModel>("choix");
    }

    [Fact]
    public void Adresse_tapée_à_la_main_quand_la_recherche_ne_donne_rien()
    {
        using var two = new TwoApps();
        two.Network.PretendKind = LinkKind.WiFi;
        two.Fill(5, 1);
        two.ShowCode();
        two.Old.Ui.Run(() =>
        {
            var page = (PairOldViewModel)two.Old.Main.Page;
            page.UseAddressCommand.Execute(null);
            page.Address = "10.1.2.3";
        });
        string code = two.New.See<PairNewViewModel>("code").Code;
        two.TypeCode(code);
        two.Old.See<PairOldViewModel>("adresse d'un autre réseau", p => p.Error is { } e && e.Contains("pas sur votre réseau"));
        two.Old.Ui.Run(() => ((PairOldViewModel)two.Old.Main.Page).Address = Assert.Single(((PairNewViewModel)two.New.Main.Page).Addresses).Address);
        two.TypeCode(code);
        two.Accept();
        two.Old.See<ChooseViewModel>("choix");
        // Même sans la recherche automatique, chacun sait par quelle liaison il passe.
        two.New.See<WaitViewModel>("liaison connue", _ => two.New.Main.Band.LinkText == "Reliés en Wi-Fi");
        two.Old.See<ChooseViewModel>("liaison connue", p => two.Old.Main.Band.LinkText == "Reliés en Wi-Fi");
    }

    [Fact]
    public void Fermer_pendant_le_choix_garde_l_association()
    {
        using var two = new TwoApps();
        two.Fill(5, 1);
        two.Pair();
        foreach (var pc in new[] { two.Old, two.New })
        {
            pc.ClickClose();
            TwoPcs.Until(() => pc.IsClosed, "fermeture sans question");
            pc.EndProgram();
        }
        two.New.Open();
        two.New.See<WaitViewModel>("attente du choix");
        two.Old.Open();
        two.Old.See<ChooseViewModel>("choix retrouvés", p => p.StartCommand.CanExecute(null));
        two.New.See<WaitViewModel>("de nouveau reliés", p => p.IsConnected);

        // Annuler l'association ramène chacun à une fin claire.
        two.New.Click<WaitViewModel>(p => p.StopCommand);
        two.New.Answer(yes: true);
        two.New.See<EndViewModel>("fin sur le nouveau PC");
        two.Old.See<EndViewModel>("fin sur l'ancien PC");
        Assert.Empty(two.Reports);
    }

    [Fact]
    public void Sans_autorisation_de_Windows()
    {
        using var two = new TwoApps();
        two.New.Firewall.UserAgrees = false;
        two.New.Open(PcRole.New);
        two.New.See<FirewallViewModel>("explication");
        two.New.Click<FirewallViewModel>(p => p.AllowCommand);
        Assert.True(two.New.See<FirewallViewModel>("refus", p => p.IsRefused).CanAllow);
        two.New.Click<FirewallViewModel>(p => p.SkipCommand);
        two.New.See<PairNewViewModel>("code quand même", p => p.Code.Length == 6);
        two.New.Click<PairNewViewModel>(p => p.BackCommand);
        two.New.See<WelcomeViewModel>("accueil");
    }
}

/// <summary>Choix des éléments, place et emplacements.</summary>
public class AppChoiceTests : AppFlowBase
{
    [Fact]
    public void Place_insuffisante_bloque_et_propose_un_autre_disque()
    {
        using var two = new TwoApps();
        two.Fill(10, 8);
        string root = Path.GetPathRoot(two.New.Profile)!;
        long free = 4L * 1024 * 1024;
        two.New.Drives = () => [new LocalDrive(root, "Windows", Interlocked.Read(ref free), 476 * Go), new LocalDrive(@"Q:\", "Données", 640 * Go, 931 * Go)];
        var choose = two.Pair();
        Assert.StartsWith("Il manque ", choose.MissingText);
        Assert.True(choose.Space!.IsBad);
        Assert.False(two.Old.Ui.Get(() => choose.StartCommand.CanExecute(null)));
        Assert.Equal("Ranger Vidéos sur Q:", Plain(choose.SuggestionText));

        two.Old.Click<ChooseViewModel>(p => p.SuggestCommand);
        two.Old.See<ChooseViewModel>("tout tient", p => p.MissingText is null && p.StartCommand.CanExecute(null) && p.Space!.Value.Contains('+'));

        // Décocher suffit aussi.
        two.Old.Ui.Run(() =>
        {
            var videos = choose.Groups[0].Rows.First(r => r.Title == "Vidéos");
            videos.Drive = videos.Drives[0];
            Assert.NotNull(choose.MissingText);
            videos.IsChecked = false;
            Assert.Null(choose.MissingText);
            videos.IsChecked = true;
        });

        // De la place se libère sur le nouveau PC : l'ancien le voit tout seul.
        Interlocked.Exchange(ref free, 100 * Go);
        two.Old.See<ChooseViewModel>("place libérée", p => p.MissingText is null && p.StartCommand.CanExecute(null));

        // Puis elle disparaît juste avant le clic : le nouveau PC refuse, et l'on peut réessayer.
        Interlocked.Exchange(ref free, 0);
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        two.Old.See<ChooseViewModel>("refus expliqué", p => p.Problem is { } text && text.Contains("plus assez de place"));
        Interlocked.Exchange(ref free, 100 * Go);
        two.Old.Click<ChooseViewModel>(p => p.RetryCommand);
        two.Old.See<ChooseViewModel>("on peut recommencer", p => p.StartCommand.CanExecute(null));
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        two.SeeSummaries();
        two.AssertIdentical();
    }

    [Fact]
    public void Documents_relié_à_OneDrive_rien_ne_part_sur_Internet()
    {
        using var two = new TwoApps();
        two.Fill(10, 1);
        two.New.CloudFolders = [two.New.Folder(KnownFolder.Documents)];
        var choose = two.Pair();
        Assert.Contains("Documents est relié à OneDrive", choose.CloudText);
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        var summary = two.SeeSummaries().New;
        Assert.Empty(Directory.GetFileSystemEntries(two.New.Folder(KnownFolder.Documents)));
        string local = Path.Combine(two.CommonFolder, "Documents");
        Assert.Equal(local, summary.Places.First(p => p.Label == "Documents").Folder);
        Assert.Empty(FolderSnapshot.Take(two.Old.Folder(KnownFolder.Documents)).Differences(FolderSnapshot.Take(local)));
    }

    /// <summary>Un seul dossier que Windows ne trouve pas empêchait le nouveau PC de se présenter : la liaison se coupait sans fin et le bouton restait gris.</summary>
    [Fact]
    public void Un_dossier_introuvable_sur_le_nouveau_PC_n_empêche_rien()
    {
        using var two = new TwoApps();
        two.Fill(10, 1);
        two.New.MissingFolders = [KnownFolder.Pictures, KnownFolder.Videos, KnownFolder.SavedGames];
        var choose = two.Pair();
        Assert.Contains("Windows ne trouve pas les dossiers Images et Vidéos.", Plain(choose.FolderText));
        Assert.Null(choose.WaitText);
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        var summary = two.SeeSummaries().New;
        foreach (var (folder, name) in new[] { (KnownFolder.Pictures, "Images"), (KnownFolder.Videos, "Vidéos") })
        {
            string place = Path.Combine(two.CommonFolder, name);
            Assert.Equal(place, summary.Places.First(p => p.Label == name).Folder);
            Assert.Empty(FolderSnapshot.Take(two.Old.Folder(folder)).Differences(FolderSnapshot.Take(place)));
        }
        Assert.Empty(FolderSnapshot.Take(two.Old.Folder(KnownFolder.Documents)).Differences(FolderSnapshot.Take(two.New.Folder(KnownFolder.Documents))));
    }

    [Fact]
    public void Des_disques_illisibles_sur_le_nouveau_PC_n_empêchent_pas_de_commencer()
    {
        using var two = new TwoApps();
        two.Fill(10, 1);
        two.New.Drives = () => throw new IOException("Lecteur en panne");
        var choose = two.Pair();
        Assert.Equal("place libre en cours de lecture", choose.Space!.Text);
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        two.SeeSummaries();
        two.AssertIdentical();
    }

    /// <summary>Un bouton gris sans raison visible laisse l'utilisateur bloqué.</summary>
    [Fact]
    public void Le_bouton_inactif_dit_toujours_pourquoi()
    {
        using var two = new TwoApps();
        two.Fill(10, 1);
        var choose = two.Pair();
        // Le bouton affiché ne change que lorsque la page le lui dit : c'est lui qui compte, pas l'état calculé à l'instant.
        bool shown = false;
        two.Old.Ui.Run(() =>
        {
            shown = choose.StartCommand.CanExecute(null);
            choose.StartCommand.CanExecuteChanged += (_, _) => shown = choose.StartCommand.CanExecute(null);
        });
        (bool Active, string? Why) Look() => two.Old.Ui.Get(() => (shown, Plain(choose.WaitText ?? choose.CutText ?? choose.Problem ?? choose.MissingText ?? choose.SteamText)));
        Assert.Equal((true, ""), Look());

        var kept = two.Old.Ui.Get(() => choose.Groups.SelectMany(g => g.Rows).Where(r => r.IsChecked).ToList());
        two.Old.Ui.Run(() => kept.ForEach(r => r.IsChecked = false));
        Assert.Equal((false, "Cochez au moins un élément pour pouvoir commencer."), Look());
        two.Old.Ui.Run(() => kept.ForEach(r => r.IsChecked = true));
        Assert.Equal((true, ""), Look());

        // Le nouveau PC est fermé : expliqué tout de suite, puis avec de quoi agir si cela dure.
        two.New.ClickClose();
        TwoPcs.Until(() => two.New.IsClosed || two.New.Ui.Get(() => two.New.Main.Dialog) is not null, "fermeture");
        if (!two.New.IsClosed) two.New.Answer(yes: true);
        TwoPcs.Until(() => two.New.IsClosed, "fermeture");
        two.New.EndProgram();
        TwoPcs.Until(() => !Look().Active, "bouton inactif");
        Assert.StartsWith("Liaison coupée, nouvel essai…", Look().Why);
        TwoPcs.Until(() =>
        {
            two.Old.Now += 5_000;
            Assert.NotEqual("", Look().Why);
            return two.Old.Ui.Get(() => choose.CutText) is not null;
        }, "conseil");
        Assert.StartsWith("La liaison est coupée. Vérifiez que l'autre PC est allumé", Look().Why);

        two.New.Open();
        TwoPcs.Until(() =>
        {
            var (active, why) = Look();
            Assert.NotEqual(active, why != ""); // Jamais gris sans raison, jamais actif avec un reproche.
            return active;
        }, "bouton de nouveau actif", 30);
    }

    [Fact]
    public void Un_dossier_ajouté_à_la_main()
    {
        using var two = new TwoApps();
        two.Fill(5, 1);
        string folder = Path.Combine(two.Old.Profile, "Généalogie");
        TestArea.Write(folder, "arbre.txt", "Famille Martin");
        var choose = two.Pair();
        two.Old.Dialogs.Folder = folder;
        two.Old.Click<ChooseViewModel>(p => p.AddFolderCommand);
        two.Old.See<ChooseViewModel>("dossier ajouté", p => !p.IsAnalysing && p.Groups[1].Rows.Any(r => r is { Title: "Généalogie", Files: 1 }));
        two.Old.Click<ChooseViewModel>(p => p.AddFolderCommand);
        Assert.Equal("Ce dossier est déjà dans la liste.", choose.Groups[1].Message);
        two.Old.Dialogs.Folder = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        two.Old.Click<ChooseViewModel>(p => p.AddFolderCommand);
        Assert.StartsWith("Ce dossier ne peut pas être copié.", choose.Groups[1].Message);

        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        var place = two.SeeSummaries().New.Places.First(p => p.Label == "Généalogie");
        Assert.Equal("Famille Martin", File.ReadAllText(Path.Combine(place.Folder, "arbre.txt")));
    }
}

public class AppCloseOldTests : AppCloseBase
{
    [Fact]
    public void Fermer_l_ancien_PC_pendant_le_transfert_puis_rouvrir_reprend_tout_seul() => CloseThenReopen(closeNew: false);
}

public class AppCloseNewTests : AppCloseBase
{
    [Fact]
    public void Fermer_le_nouveau_PC_pendant_le_transfert_puis_rouvrir_reprend_tout_seul() => CloseThenReopen(closeNew: true);
}

/// <summary>Fermeture de la fenêtre pendant le transfert.</summary>
public abstract class AppCloseBase : AppFlowBase
{
    protected static void CloseThenReopen(bool closeNew)
    {
        using var two = new TwoApps();
        two.Fill(400, 40, heavy: true);
        two.Pair();
        two.StartAndSeeMoving();
        var closed = closeNew ? two.New : two.Old;

        // La fenêtre demande d'abord confirmation, et « Continuer » ne change rien.
        closed.ClickClose();
        Assert.Equal("Continuer le transfert", closed.Answer(yes: false).No);
        Assert.False(closed.IsClosed);
        closed.ClickClose();
        closed.Answer(yes: true);
        TwoPcs.Until(() => closed.IsClosed, "fermeture");
        closed.EndProgram();
        Assert.False(closed.KeepsAwake);
        Assert.True(!closeNew || closed.Firewall.KeptForResume);

        // Rouvrir suffit : ni code, ni choix à refaire.
        closed.Open();
        two.SeeSummaries();
        two.AssertIdentical();
        Assert.Single(two.Reports);
    }
}

/// <summary>Pause gardée après la fermeture des deux PC.</summary>
public class AppPauseTests : AppFlowBase
{
    [Fact]
    public void La_pause_survit_à_la_fermeture()
    {
        using var two = new TwoApps();
        two.Fill(400, 40, heavy: true);
        two.Pair();
        two.StartAndSeeMoving();
        two.Old.See<TransferViewModel>("suivi sur l'ancien PC", p => p.PauseCommand.CanExecute(null));
        two.Old.Click<TransferViewModel>(p => p.PauseCommand);
        two.New.See<TransferViewModel>("pause", p => p.IsPaused);
        two.Old.See<TransferViewModel>("pause vue de l'ancien PC", p => p.IsPaused);
        // En pause, Windows peut dormir, mais la reprise reste possible.
        Assert.False(two.New.KeepsAwake || two.Old.KeepsAwake);
        Assert.True(two.New.Firewall.KeptForResume && two.New.ReopensAfterRestart);

        foreach (var pc in new[] { two.New, two.Old })
        {
            pc.ClickClose();
            pc.Answer(yes: true);
            TwoPcs.Until(() => pc.IsClosed, "fermeture");
            pc.EndProgram();
        }
        two.Old.Open();
        two.New.Open();
        two.Old.See<TransferViewModel>("toujours en pause", p => p.IsPaused && p.ResumeCommand.CanExecute(null));
        two.New.Click<TransferViewModel>(p => p.ResumeCommand);
        two.SeeSummaries();
        two.AssertIdentical();
    }
}

/// <summary>Arrêt demandé en cours de route.</summary>
public class AppStopTests : AppFlowBase
{
    [Fact]
    public void Arrêter_range_tout_et_garde_ce_qui_est_copié()
    {
        using var two = new TwoApps();
        two.Fill(400, 40, heavy: true);
        two.Pair();
        two.StartAndSeeMoving();
        two.Old.See<TransferViewModel>("suivi sur l'ancien PC");
        two.Old.Click<TransferViewModel>(p => p.StopCommand);
        Assert.True(two.Old.Answer(yes: true).IsRisky);
        Assert.Equal("Le transfert est arrêté", two.Old.See<EndViewModel>("fin sur l'ancien PC").Title);
        var summary = two.New.See<SummaryViewModel>("bilan partiel");
        Assert.Equal("Transfert arrêté", summary.Title);
        Assert.Contains(summary.Lines, l => l.Label == "pas encore copiés");
        Assert.Contains("Transfert arrêté avant la fin", File.ReadAllText(Assert.Single(two.Reports)));
        Assert.Empty(Directory.GetFiles(two.New.Profile, "*.partial", SearchOption.AllDirectories));
        two.New.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.New);

        // On peut recommencer aussitôt : ce qui est déjà là est reconnu.
        two.Old.Click<EndViewModel>(p => p.HomeCommand);
        two.Old.EndProgram();
        two.Pair();
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        Assert.Contains(two.SeeSummaries().New.Lines, l => l.Label == "fichiers ignorés");
        two.AssertIdentical(folderDates: false);
    }
}

/// <summary>Du premier clic au bilan.</summary>
public class AppSummaryTests : AppFlowBase
{
    [Fact]
    public void Du_premier_clic_au_bilan()
    {
        using var two = new TwoApps();
        two.Fill();
        var before = FolderSnapshot.Take(two.Old.Profile);

        var choose = two.Pair();
        Assert.True(two.New.Firewall.IsOpenedByUs);
        Assert.Equal(["Bureau", "Documents", "Images", "Vidéos"], two.Old.Ui.Get(() => choose.Groups[0].Rows.Where(r => r.IsTaken).Select(r => r.Title).ToArray()));
        var measured = two.Old.See<ChooseViewModel>("durée estimée", p => p.Duration is { Value: not "…" });
        Assert.Null(measured.MissingText);
        Assert.StartsWith("à copier, ", measured.Total!.Text);
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);

        var (onNew, onOld) = two.SeeSummaries();
        Assert.Equal(("C'est terminé", "C'est terminé"), (onNew.Title, onOld.Title));
        Assert.Equal("Tout ce que vous avez choisi a été copié, puis vérifié.", onNew.Lead);
        Assert.Equal(onNew.Lines.Select(l => l.Figure).Take(2), onOld.Lines.Select(l => l.Figure).Take(2));
        Assert.False(onNew.CanRetry || onOld.CanRetry);
        Assert.True(two.New.Dialogs.Attention > 0 && two.Old.Dialogs.Attention > 0);
        two.AssertIdentical();
        Assert.Empty(before.Differences(FolderSnapshot.Take(two.Old.Profile)));

        // Le rapport est déjà enregistré, et se copie ailleurs à la demande.
        string report = Assert.Single(two.Reports);
        two.New.Click<SummaryViewModel>(p => p.OpenReportCommand);
        Assert.Equal(report, Assert.Single(two.New.Dialogs.Opened));
        two.New.Dialogs.ReportFile = Path.Combine(two.New.Folder(KnownFolder.Desktop), "copie.html");
        two.New.Click<SummaryViewModel>(p => p.SaveReportCommand);
        Assert.Equal(File.ReadAllBytes(report), File.ReadAllBytes(two.New.Dialogs.ReportFile));

        two.Old.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.Old);
        two.New.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.New);
        Assert.True(File.Exists(report));
    }

    [Fact]
    public void Terminer_sur_le_nouveau_PC_prévient_l_ancien()
    {
        using var two = new TwoApps();
        two.Fill(10, 1);
        two.Pair();
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);
        two.SeeSummaries();
        two.New.Click<SummaryViewModel>(p => p.FinishCommand);
        AssertCleanEnd(two.New);
        var end = two.Old.See<EndViewModel>("fin sur l'ancien PC");
        Assert.Equal("Tout est terminé", end.Title);
        Assert.DoesNotContain("sauf", end.Lead);
        two.Old.Click<EndViewModel>(p => p.CloseCommand);
        AssertCleanEnd(two.Old);
    }

    [Fact]
    public void Un_fichier_ouvert_ailleurs_se_réessaie_à_la_fin()
    {
        using var two = new TwoApps();
        two.Fill(20, 1);
        string locked = TestArea.Write(two.Old.Folder(KnownFolder.Documents), @"Outlook\archive.pst", "courrier");
        two.Pair();
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            two.Old.Click<ChooseViewModel>(p => p.StartCommand);
            var (onNew, onOld) = two.SeeSummaries();
            Assert.Equal(("Terminé, sauf 1 fichier", "Terminé, sauf 1 fichier"), (Plain(onNew.Title), Plain(onOld.Title)));
            Assert.Equal(("Documents", @"Outlook\archive.pst", Reasons.Describe(Reason.Locked)), (onNew.Failures[0].Where, onNew.Failures[0].Path, onNew.Failures[0].Reason));
            Assert.Contains("archive.pst", File.ReadAllText(Assert.Single(two.Reports)));

            // Réessayer sans avoir fermé le programme : le bilan revient, toujours honnête.
            two.New.Click<SummaryViewModel>(p => p.RetryCommand);
            two.New.See<SummaryViewModel>("nouveau bilan", p => p != onNew && Plain(p.Title) == "Terminé, sauf 1 fichier");
            Assert.Single(two.Reports);
        }

        // Quitter à ce moment-là demande confirmation.
        two.Old.See<SummaryViewModel>("bilan de l'ancien PC", p => p.RetryCommand.CanExecute(null));
        two.Old.Click<SummaryViewModel>(p => p.FinishCommand);
        two.Old.Answer(yes: false);
        two.Old.Click<SummaryViewModel>(p => p.RetryCommand);
        two.SeeSummaries(p => p.Title == "C'est terminé");
        two.AssertIdentical();
        Assert.DoesNotContain("archive.pst", File.ReadAllText(Assert.Single(two.Reports)));
    }

    [Fact]
    public void Un_élément_illisible_ou_resté_en_ligne_est_annoncé_sur_les_deux_PC()
    {
        using var two = new TwoApps();
        two.Fill(10, 1);
        string documents = two.Old.Folder(KnownFolder.Documents);
        TestArea.Write(documents, "demi-emoji \uD83D.txt", "nom abîmé");
        File.SetAttributes(TestArea.Write(documents, "nuage.docx", "en ligne"), FileAttributes.Offline);
        var choose = two.Pair();
        Assert.Contains("1 fichier n'existe qu'en ligne", Plain(two.Old.Ui.Get(() => choose.Groups[0].Rows.First(r => r.Title == "Documents").Note)));
        two.Old.Click<ChooseViewModel>(p => p.StartCommand);

        var (onNew, onOld) = two.SeeSummaries();
        foreach (var page in new[] { onNew, onOld })
        {
            Assert.Equal("Terminé, sauf 1 élément", Plain(page.Title));
            Assert.Contains(page.Lines, l => l.Label == "élément illisible" && l.Kind == LineKind.Bad);
            Assert.Contains(page.Lines, l => l.Label == "fichier resté en ligne");
            Assert.False(page.CanRetry);
        }
        Assert.Equal(Reasons.Describe(Reason.UnreadableName), Assert.Single(onNew.Failures).Reason);
        string report = File.ReadAllText(Assert.Single(two.Reports));
        Assert.Contains("class=\"bilan ko\"", report);
        Assert.Contains("nuage.docx", report);

        two.New.Click<SummaryViewModel>(p => p.FinishCommand);
        Assert.Contains("sauf 1 élément", Plain(two.Old.See<EndViewModel>("fin sur l'ancien PC").Lead));
    }
}
