using System.IO;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Report;
using PcSwitch.Core.Scan;
using PcSwitch.Core.Software;
using PcSwitch.Core.Steam;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

/// <summary>Le parcours sur le nouveau PC : autorisation, code, attente, transfert, logiciels, bilan.</summary>
public sealed class NewPcFlow(AppEnvironment env, IShell shell) : Flow(env, shell)
{
    private NewPcHost? _host;

    /// <summary>Session rouverte seulement pour finir (logiciels, bilan) : l'ancien PC ne sert plus, aucune liaison n'est ouverte.</summary>
    private NewPcSession? _ending;

    /// <summary>L'ancien PC est parti, ou a arrêté un nouvel essai pendant que l'utilisateur s'occupait des logiciels.</summary>
    private bool _peerGone, _peerStopped;

    /// <summary>Ce qui a été fait des logiciels, une fois leur page passée.</summary>
    private IReadOnlyList<SoftwareLine>? _software;
    private bool _reading;
    private int _shownRun = -1;
    private TransferPhase _lastPhase;

    private NewPcSession? Session => _ending ?? _host?.Session;

    protected override bool IsTransferring => Session is { } s && s.Phase is not (TransferPhase.WaitingForChoice or TransferPhase.Finished);

    public override async void Start(SavedSession? saved)
    {
        Shell.Band.Begin(PcRole.New, Env.PcName, saved?.PeerName);
        if (saved is not null)
        {
            Show(new LoadingViewModel("Un instant, PC Switch retrouve votre transfert…"));
            var ending = await Task.Run(() => OpenEnding(saved));
            if (IsOver)
            {
                ending?.Dispose();
                return;
            }
            if (ending is not null)
            {
                (_ending, _peerGone) = (ending, true);
                Refresh();
                return;
            }
        }
        // La lecture du pare-feu peut prendre une seconde : la fenêtre ne doit pas se figer.
        var status = await Task.Run(Env.Firewall.Check);
        if (IsOver) return;
        if (status is FirewallStatus.NeedsRule or FirewallStatus.BlocksEverything) Show(new FirewallViewModel(Env, status, OpenHost, Shell.GoHome));
        else OpenHost();
    }

    /// <summary>Tout était déjà copié à la fermeture : inutile d'attendre l'ancien PC ou de redemander une autorisation à Windows.</summary>
    private NewPcSession? OpenEnding(SavedSession saved)
    {
        try
        {
            if (!NewPcSession.NeedsOnlyItsEnd(Env.Files)) return null;
            var session = CreateSession(saved);
            if (session.Phase == TransferPhase.Finished) return session;
            session.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            // L'ouverture normale expliquera le problème s'il persiste.
            Log.Write("Reprise de la fin", e);
        }
        return null;
    }

    private async void OpenHost()
    {
        try
        {
            // Relire un gros journal peut prendre un moment.
            var host = await Task.Run(() => new NewPcHost(Env.Network, Env.Files, Env.PcName, CreateSession));
            if (IsOver)
            {
                host.Dispose();
                return;
            }
            _host = host;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Write("Ouverture sur le nouveau PC", e);
            Show(new TroubleViewModel("PC Switch n'arrive pas à démarrer ici",
                "Un autre programme gêne peut-être, ou le disque est plein. Fermez les autres programmes, libérez un peu de place, puis réessayez.", "Réessayer", OpenHost, Shell.GoHome));
            return;
        }
        _host.PairingRequested += request => Env.Ui.Post(() =>
        {
            if (Page is PairNewViewModel page) page.OnRequested(request);
            else request.Refuse();
        });
        _host.PairingFailed += failure => Env.Ui.Post(() => (Page as PairNewViewModel)?.OnFailed(failure));
        _host.Start();
        Refresh();
    }

    private NewPcSession CreateSession(SavedSession saved)
    {
        var planner = Env.CreatePlanner();
        var session = new NewPcSession(saved, Env.Files, planner, Env.Options, Env.Timings, connection => Describe(planner, saved, connection));
        session.Changed += RefreshSoon;
        session.PeerFinished += _ => Env.Ui.Post(OnPeerFinished);
        return session;
    }

    /// <summary>Chaque renseignement est lu à part : ce qui reste illisible manque, sans priver l'ancien PC des autres.</summary>
    private NewPcHello Describe(DestinationPlanner planner, SavedSession saved, PeerConnection connection) => new(
        Env.PcName, connection.Path.Local.Kind, connection.Path.Local.BitsPerSecond, ReadOr("Batterie", () => Env.Power().OnBattery, false), saved.NewPcId,
        ReadOr<IReadOnlyList<DriveSpace>>("Disques", () => [.. planner.ReadDrives().Select(d => new DriveSpace(d.Root, d.Label, d.Free, d.Total))], []),
        [.. Enum.GetValues<RootKind>().Select(kind => ReadOr("Emplacement " + kind, () =>
        {
            var (drive, keptOutOfCloud, folderMissing) = planner.DefaultDrive(kind);
            return new PlannedPlace(kind, drive, keptOutOfCloud) { FolderMissing = folderMissing };
        }, null)).OfType<PlannedPlace>()],
        default) { Steam = ReadOr("Steam", ReadSteam, null) };

    private static T ReadOr<T>(string what, Func<T> read, T otherwise)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.WriteRepeated("Présentation de ce PC, " + what, e);
            return otherwise;
        }
    }

    private SteamState ReadSteam() => Env.Steam.Find() is { } steam ? new SteamState(true, Env.Steam.IsRunning, SteamFiles.ReadAppIds(steam)) : new SteamState(false, false, []);

    protected override void Refresh()
    {
        if (Session is not { } session)
        {
            if (_host is not null && Page is not PairNewViewModel) Show(new PairNewViewModel(Env, _host, Shell.GoHome));
            return;
        }

        var phase = session.Phase;
        bool finished = phase == TransferPhase.Finished;
        Shell.Band.Update(finished ? LinkState.Done : StateOf(session.IsConnected), session.Peer?.Link ?? LinkKind.Unknown, session.Peer?.Name ?? session.PeerName);
        Protect(awake: !IsWaitingForUser(phase), resumable: IsTransferring, reopen: finished && Page is SoftwareViewModel);

        if (phase == TransferPhase.WaitingForChoice)
        {
            if (Page is not WaitViewModel) Show(new WaitViewModel(Env, StopCommand));
            var wait = (WaitViewModel)Page!;
            wait.IsConnected = session.IsConnected;
            wait.OldPcHasGames = session.Peer is { HasSteamGames: true };
        }
        else if (!finished)
        {
            if (Page is TransferViewModel transfer) transfer.Refresh();
            // L'ancien PC réessaie les erreurs pendant que l'utilisateur s'occupe des logiciels : sa page reste en place.
            else if (Page is not SoftwareViewModel) ShowTransfer(session);
            if (phase != _lastPhase && phase is TransferPhase.DiskFull or TransferPhase.DestinationLost) Env.Dialogs.CallAttention();
        }
        else if (_shownRun != session.Runs)
        {
            ShowEnd(session);
        }
        _lastPhase = phase;
    }

    private void ShowTransfer(NewPcSession session) => Show(new TransferViewModel(Env, new NewPcSide(session), Shell.Band, PcRole.New, StopCommand,
        hasGames: session.Journal?.ReadRoots().Any(r => r.Kind == RootKind.SteamGame) == true));

    /// <summary>Tout est copié : le fond d'écran et le rapport d'abord, puis la page des logiciels, enfin le bilan.</summary>
    private async void ShowEnd(NewPcSession session)
    {
        if (_reading) return;
        _reading = true;
        Shell.Band.Fraction = 1;
        Shell.Band.IsMoving = false;
        int run = session.Runs;
        var known = _software;
        var (results, software, done) = await Task.Run(() => ReadEnd(session.Journal!, session, known, completed: true));
        _reading = false;
        if (IsOver || session.Phase != TransferPhase.Finished) return;
        if (known != _software)
        {
            RefreshSoon(); // La page des logiciels vient d'être passée : tout est à relire avec eux.
            return;
        }
        _software = done;
        _shownRun = run;
        if (_software is null && software.Count > 0)
        {
            if (Page is not SoftwareViewModel) Show(new SoftwareViewModel(Env, software, lines => OnSoftwareDone(session, lines)));
            RemindErrors(session);
        }
        else
        {
            Show(new SummaryViewModel(Env, PcRole.New, results, session.Progress, completed: true, _peerGone ? null : () => Retry(session), FinishAsync));
        }
        Env.Dialogs.CallAttention();
        RefreshSoon(); // Un nouvel essai a pu se terminer pendant cette lecture.
    }

    private void RemindErrors(NewPcSession session)
    {
        if (Page is not SoftwareViewModel page) return;
        page.Reminder = session.Progress.FailedFiles is > 0 and var failed
            ? Fr.Count(failed, "fichier n'a pas pu être copié", "fichiers n'ont pas pu être copiés") + (_peerGone ? ". Le bilan, juste après, en donne la liste." : ". Laissez l'ancien PC allumé : vous pourrez réessayer au bilan, juste après.")
            : null;
    }

    /// <summary>La page des logiciels est passée, qu'ils soient installés ou non.</summary>
    private async void OnSoftwareDone(NewPcSession session, IReadOnlyList<SoftwareLine> lines)
    {
        _software = lines;
        Show(new LoadingViewModel("Un instant, PC Switch prépare votre bilan…"));
        await Task.Run(() =>
        {
            try
            {
                new FinalSteps(session.Journal!).SoftwareResults = lines;
            }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                // Au pire, la page des logiciels reviendra si l'application est fermée avant la fin.
                Log.Write("Enregistrement des logiciels", e);
            }
        });
        if (IsOver) return;
        if (_peerStopped)
        {
            await StopAsync();
            return;
        }
        _shownRun = -1; // Le rapport est à refaire, avec les logiciels.
        Refresh();
    }

    private void Retry(NewPcSession session)
    {
        session.RetryErrors();
        // Tout de suite, car un nouvel essai peut finir avant même le prochain rafraîchissement.
        ShowTransfer(session);
        RefreshSoon();
    }

    /// <summary>Bilan détaillé, logiciels à proposer, et ce qui en a été fait. Bilan null si le journal ne répond plus : l'écran se contente alors des totaux.</summary>
    /// <param name="done">Ce qui a été fait des logiciels, si leur page vient d'être passée ; sinon le journal le dit.</param>
    private (TransferResults? Results, IReadOnlyList<SoftwareEntry> Software, IReadOnlyList<SoftwareLine>? Done) ReadEnd(TransferJournal journal, NewPcSession session, IReadOnlyList<SoftwareLine>? done, bool completed)
    {
        try
        {
            var final = new FinalSteps(journal);
            if (completed) final.ApplyWallpaper(Env.Wallpaper);
            var software = final.Software;
            done ??= final.SoftwareResults;
            string folder = Path.Combine(Env.Folders.FindOrCreate(KnownFolder.Profile), DestinationPlanner.CommonFolder);
            var results = TransferResults.Read(journal, new ReportDetails
            {
                OldPc = session.Peer?.Name ?? session.PeerName,
                NewPc = Env.PcName,
                When = DateTime.Now,
                Completed = completed,
                NotChosen = HtmlReport.ReadNotChosen(journal.GetMeta(NewPcSession.NotChosenKey)),
                Software = done ?? [],
                NextSteps = NextSteps.Read(journal, Env.Steam.Find()?.Libraries ?? [], done?.Count(l => l.NeedsAttention) ?? software.Count, final.WallpaperApplied),
            }, folder, final.Report);
            if (results.ReportFile is not null) final.Report = results.ReportFile;
            return (results, software, done);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.Write("Lecture du bilan", e);
            return (null, [], done);
        }
    }

    /// <summary>L'ancien PC a dit au revoir.</summary>
    private async void OnPeerFinished()
    {
        if (IsOver || Session is not { } session) return;
        _peerGone = true;
        bool stopped = session.Phase != TransferPhase.Finished;
        if (stopped && Page is not SoftwareViewModel)
        {
            await StopAsync();
            return;
        }
        _peerStopped = stopped; // Les logiciels n'ont pas besoin de lui : on finit d'abord avec eux.
        (Page as SummaryViewModel)?.PeerIsGone();
        RemindErrors(session);
    }

    /// <summary>« Terminer » : efface l'association et referme le passage dans la protection de Windows.</summary>
    private async Task FinishAsync()
    {
        if (!await ConfirmLeavingErrorsAsync() || IsOver) return;
        IsOver = true;
        Protect(awake: false, resumable: false);
        var session = Session!;
        await Task.Run(() => session.Finish(completed: true));
        await EndAsync(completed: true, alreadyTold: true);
    }

    protected override async Task StopAsync()
    {
        if (IsOver) return;
        IsOver = true;
        Protect(awake: false, resumable: false);
        Show(new LoadingViewModel("Arrêt du transfert…"));
        var session = Session!;
        TransferResults? results = null;
        var progress = session.Progress;
        // Rien de copié : ni bilan à montrer, ni rapport à laisser derrière soi.
        await Task.Run(() => session.Finish(completed: false, journal => results = progress.DoneFiles > 0 ? ReadEnd(journal, session, _software, completed: false).Results : null));
        Shell.Band.Update(LinkState.None, LinkKind.Unknown, null);
        if (results is not null) Show(new SummaryViewModel(Env, PcRole.New, results, progress, completed: false, null, () => EndAsync(completed: false, alreadyTold: true)));
        else await EndAsync(completed: false, alreadyTold: false);
    }

    /// <param name="alreadyTold">L'utilisateur vient de lire le bilan : inutile d'ajouter une page s'il ne reste rien à faire.</param>
    private async Task EndAsync(bool completed, bool alreadyTold)
    {
        bool closed = await Env.Firewall.CloseAsync();
        if (closed && alreadyTold) Shell.CloseWindow();
        else Show(new EndViewModel(Env, Shell, PcRole.New, completed, passageOpen: !closed));
    }

    public override async Task<bool> ConfirmCloseAsync()
    {
        if (IsOver || Session is not { } session)
        {
            // Pas encore associé : rien à garder, le passage se referme.
            await Env.Firewall.CloseAsync();
            return true;
        }
        if (IsTransferring) return await ConfirmCloseDuringTransferAsync();
        if (Page is SoftwareViewModel software && !await Shell.AskAsync(software.IsInstalling
            ? new Question("Fermer pendant une installation ?", "Le logiciel en cours finira de s'installer tout seul, mais pas les suivants. Rouvrez PC Switch sur ce PC pour continuer.", "Fermer quand même", "Continuer les installations")
            : new Question("Fermer avant la fin ?", "La copie est terminée, mais il reste vos logiciels et le bilan. Rouvrez PC Switch sur ce PC pour les retrouver.", "Fermer quand même", "Rester ici"))) return false;
        if (!await ConfirmLeavingErrorsAsync()) return false;
        if (session.Phase == TransferPhase.Finished && !IsOver)
        {
            IsOver = true;
            Protect(awake: false, resumable: false);
            // Tant que le bilan n'a pas été vu, tout est gardé : l'application y reviendra à la prochaine ouverture.
            if (Page is SummaryViewModel) await Task.Run(() => session.Finish(completed: true));
            await Env.Firewall.CloseAsync();
        }
        return true;
    }

    public override void Dispose()
    {
        _ending?.Dispose();
        _host?.Dispose();
    }
}
