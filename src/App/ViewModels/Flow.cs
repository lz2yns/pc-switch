using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

/// <summary>Enchaînement des pages sur l'un des deux PC, guidé par l'état réel du transfert.</summary>
public abstract class Flow : IDisposable
{
    private IDisposable? _awake;
    private bool _resumable, _reopens;
    private int _refreshAsked;

    protected Flow(AppEnvironment env, IShell shell)
    {
        Env = env;
        Shell = shell;
        StopCommand = new AsyncCommand(AskToStopAsync);
    }

    protected AppEnvironment Env { get; }
    protected IShell Shell { get; }
    protected AsyncCommand StopCommand { get; }
    protected PageViewModel? Page { get; private set; }

    /// <summary>Le parcours est fini ou abandonné : les nouvelles tardives du réseau ne changent plus rien.</summary>
    protected bool IsOver { get; set; }

    public abstract void Start(SavedSession? saved);

    /// <summary>Choisit la page qui correspond à l'état du transfert.</summary>
    protected abstract void Refresh();
    protected abstract Task StopAsync();
    protected abstract bool IsTransferring { get; }

    /// <summary>L'utilisateur ferme la fenêtre. Faux s'il change d'avis.</summary>
    public abstract Task<bool> ConfirmCloseAsync();

    /// <summary>Ferme les liaisons et les journaux. Peut durer quelques secondes.</summary>
    public abstract void Dispose();

    /// <summary>On quitte ce parcours : plus rien ne s'affiche et ce PC a de nouveau le droit de dormir.</summary>
    /// <remarks>Un transfert interrompu garde son autorisation, pour pouvoir reprendre à la prochaine ouverture.</remarks>
    public void Release()
    {
        IsOver = true;
        Protect(awake: false, _resumable, _reopens);
    }

    protected void Show(PageViewModel page)
    {
        Page = page;
        Shell.Show(page);
    }

    /// <summary>À brancher sur les événements du réseau : regroupe les demandes rapprochées et revient sur le fil de l'interface.</summary>
    protected void RefreshSoon()
    {
        if (Interlocked.Exchange(ref _refreshAsked, 1) != 0) return;
        Env.Ui.Post(() =>
        {
            Volatile.Write(ref _refreshAsked, 0);
            if (!IsOver) Refresh();
        });
    }

    /// <param name="awake">Ce PC ne doit pas se mettre en veille.</param>
    /// <param name="resumable">Un transfert est commencé, même en pause : si l'application s'arrête, elle devra pouvoir reprendre.</param>
    /// <param name="reopen">Il reste quelque chose à faire ici : si Windows redémarre, il rouvrira l'application. Toujours vrai pendant un transfert.</param>
    protected void Protect(bool awake, bool resumable, bool reopen = false)
    {
        if (awake && _awake is null) _awake = Env.KeepAwake();
        else if (!awake && _awake is not null)
        {
            _awake.Dispose();
            _awake = null;
        }
        reopen |= resumable;
        if (reopen != _reopens) Env.ReopenAfterRestart(_reopens = reopen);
        if (resumable != _resumable) Env.Firewall.KeepIfInterrupted(_resumable = resumable);
    }

    private async Task AskToStopAsync()
    {
        bool started = IsTransferring;
        bool sure = await Shell.AskAsync(started
            ? new Question("Arrêter le transfert ?", "Ce qui est déjà copié restera sur le nouveau PC, mais il faudra tout recommencer pour copier le reste. Pour une simple interruption, utilisez plutôt Pause.", "Arrêter le transfert", "Continuer", IsRisky: true)
            : new Question("Annuler l'association ?", "Les deux PC ne seront plus reliés. Il faudra taper un nouveau code pour recommencer.", "Annuler l'association", "Rester associé"));
        if (sure && !IsOver) await StopAsync();
    }

    /// <summary>Quitter le bilan fait perdre la possibilité de réessayer : la question n'est posée que dans ce cas.</summary>
    protected async Task<bool> ConfirmLeavingErrorsAsync() => Page is not SummaryViewModel { CanRetry: true } || await Shell.AskAsync(new Question(
        "Terminer maintenant ?", "Quelques fichiers n'ont pas pu être copiés. Ils resteront sur l'ancien PC, et il faudra refaire une association pour les réessayer.", "Terminer", "Revenir au bilan"));

    protected async Task<bool> ConfirmCloseDuringTransferAsync() => await Shell.AskAsync(new Question(
        "Fermer PC Switch pendant le transfert ?",
        "Le transfert va s'interrompre. Rien n'est perdu : rouvrez PC Switch sur ce PC et il reprendra où il en était.",
        "Fermer quand même", "Continuer le transfert"));

    protected static LinkState StateOf(bool connected) => connected ? LinkState.Connected : LinkState.Lost;

    protected static bool IsWaitingForUser(TransferPhase phase) =>
        phase is TransferPhase.Finished or TransferPhase.Paused or TransferPhase.DiskFull or TransferPhase.DestinationLost;
}
