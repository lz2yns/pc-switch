using System.IO;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Core.Report;
using PcSwitch.Core.Steam;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

/// <summary>Le parcours sur l'ancien PC : association, choix, transfert, bilan.</summary>
public sealed class OldPcFlow(AppEnvironment env, IShell shell) : Flow(env, shell)
{
    private DiscoveryClient? _discovery;
    private OldPcSession? _session;
    private ChooseViewModel? _choices;

    protected override bool IsTransferring => _session is { HasStarted: true } s && s.Status?.Phase != TransferPhase.Finished;

    public override void Start(SavedSession? saved)
    {
        Shell.Band.Begin(PcRole.Old, Env.PcName, saved?.PeerName);
        _discovery = new DiscoveryClient(Env.Network);
        _discovery.Start();
        if (saved is not null)
        {
            Open(saved);
            return;
        }
        var page = new PairOldViewModel(Env, _discovery, Open, Shell.GoHome);
        page.PropertyChanged += (_, _) => DescribeSearch(page);
        Show(page);
        DescribeSearch(page);
    }

    private void DescribeSearch(PairOldViewModel page)
    {
        if (Page != page || _session is not null) return;
        if (page.Selected is { } pc) Shell.Band.Update(LinkState.Waiting, LinkKind.Unknown, pc.Name);
        Shell.Band.Say(page.IsWaiting ? "En attente de votre accord…" : page.IsConnecting ? "Association en cours…" : page.HasPcs ? "Nouveau PC trouvé" : "Recherche du nouveau PC…");
    }

    private void Open(SavedSession saved)
    {
        // Lu une seule fois, au moment de se présenter : le nouveau PC saura s'il doit parler de Steam.
        var hasGames = new Lazy<bool>(() => Env.Steam.Find() is { } steam && SteamFiles.ReadGames(steam).Count > 0);
        var session = new OldPcSession(saved, Env.Files, Env.Network, _discovery, Env.Options, Env.Timings,
            path => new OldPcHello(Env.PcName, path.Kind, Env.Power().OnBattery) { HasSteamGames = hasGames.Value });
        session.Changed += RefreshSoon;
        session.PeerFinished += completed => Env.Ui.Post(() => OnPeerFinished(completed));
        _session = session;
        session.Start();
        Refresh();
    }

    protected override void Refresh()
    {
        if (_session is not { } session) return;
        var phase = session.Status?.Phase ?? TransferPhase.WaitingForChoice;
        bool finished = session.HasStarted && phase == TransferPhase.Finished;
        Shell.Band.Update(finished ? LinkState.Done : StateOf(session.IsConnected), session.Path?.Kind ?? LinkKind.Unknown, session.Peer?.Name ?? session.PeerName);
        // Dès l'association : si ce PC s'endormait pendant l'analyse ou les choix, la liaison se couperait.
        Protect(awake: !IsWaitingForUser(phase), resumable: IsTransferring);

        // Tant que le nouveau PC n'a pas accepté la demande, on reste sur les choix : il peut encore la refuser.
        if (Page is ChooseViewModel choose && (!session.HasStarted || phase == TransferPhase.WaitingForChoice)) choose.Refresh();
        else if (!session.HasStarted) ShowChoices(session);
        else if (finished) ShowSummary(session);
        else if (Page is TransferViewModel transfer) transfer.Refresh();
        else ShowTransfer(session);
    }

    private void ShowTransfer(OldPcSession session) => Show(new TransferViewModel(Env, new OldPcSide(session), Shell.Band, PcRole.Old, StopCommand,
        hasGames: session.Manifest?.Roots.Any(r => r is { Selected: true, Kind: RootKind.SteamGame }) == true));

    private void ShowChoices(OldPcSession session)
    {
        if (Page is TroubleViewModel) return; // L'utilisateur fait de la place : c'est lui qui relance.
        try
        {
            Show(_choices = new ChooseViewModel(Env, session, Shell, StopCommand));
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.Write("Création de la liste", e);
            Show(new TroubleViewModel("PC Switch n'arrive pas à écrire sur ce PC",
                "Le disque est sans doute plein. Videz la corbeille ou libérez un peu de place, puis réessayez. Rien n'a été effacé.", "Réessayer", () =>
                {
                    Show(new LoadingViewModel("Un instant…"));
                    Refresh();
                }));
        }
    }

    private void ShowSummary(OldPcSession session)
    {
        if (Page is SummaryViewModel summary)
        {
            summary.IsReachable = session.IsConnected;
            return;
        }
        Shell.Band.Fraction = 1;
        Shell.Band.IsMoving = false;
        Show(new SummaryViewModel(Env, PcRole.Old, null, session.Status!.Progress, completed: true, () => Retry(session), FinishAsync) { IsReachable = session.IsConnected });
        Env.Dialogs.CallAttention();
    }

    private void Retry(OldPcSession session)
    {
        session.Ask(CommandKind.RetryErrors);
        // La réponse du nouveau PC (en cours, puis terminé) rafraîchira la page.
        ShowTransfer(session);
    }

    private async Task FinishAsync()
    {
        if (!await ConfirmLeavingErrorsAsync() || IsOver) return;
        await EndAsync(completed: true, alreadyTold: true);
    }

    /// <summary>Le nouveau PC a dit au revoir.</summary>
    private async void OnPeerFinished(bool completed)
    {
        if (!IsOver) await EndAsync(completed, alreadyTold: false);
    }

    protected override Task StopAsync() => EndAsync(completed: false, alreadyTold: false);

    /// <param name="alreadyTold">L'utilisateur vient de lire le bilan et a cliqué sur « Terminer ».</param>
    private async Task EndAsync(bool completed, bool alreadyTold)
    {
        IsOver = true;
        Protect(awake: false, resumable: false);
        if (!alreadyTold) Show(new LoadingViewModel(completed ? "Un instant…" : "Arrêt du transfert…"));
        var session = _session!;
        await Task.Run(() =>
        {
            _choices?.Closed.Wait(); // L'analyse et les préparations finissent d'écrire avant que tout soit effacé.
            session.Finish(completed);
        });
        if (alreadyTold)
        {
            Shell.CloseWindow();
            return;
        }
        Shell.Band.Update(completed ? LinkState.Done : LinkState.None, LinkKind.Unknown, null);
        Show(new EndViewModel(Env, Shell, PcRole.Old, completed, passageOpen: false) { Balance = session.Status is { } last ? Balance.Of(last.Progress) : null });
    }

    public override async Task<bool> ConfirmCloseAsync()
    {
        if (IsOver || _session is not { } session) return true;
        if (IsTransferring) return await ConfirmCloseDuringTransferAsync();
        if (!session.HasStarted) return true; // L'association est gardée : rouvrir l'application suffit pour continuer.
        if (!await ConfirmLeavingErrorsAsync()) return false;
        IsOver = true;
        await Task.Run(() => session.Finish(completed: true));
        return true;
    }

    public override void Dispose()
    {
        _choices?.Closed.Wait();
        _session?.Dispose();
        _discovery?.Dispose();
    }
}
