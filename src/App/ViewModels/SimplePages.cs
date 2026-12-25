using System.IO;
using System.Windows.Input;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Core.IO;
using PcSwitch.Core.Report;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

/// <summary>Écran 1 : devant quel PC est-on ?</summary>
public sealed class WelcomeViewModel(Action<PcRole> choose) : PageViewModel
{
    public override bool ShowsBand => false;

    /// <summary>PC Switch vient d'être posé sur ce PC : la clé n'est plus utile.</summary>
    public bool CanRemoveKey { get; init; }

    /// <summary>L'utilisateur a préféré le laisser sur la clé (ou ailleurs) : elle ne doit pas bouger.</summary>
    public string? KeepKey { get; init; }
    public ICommand OldCommand { get; } = new RelayCommand(() => choose(PcRole.Old));
    public ICommand NewCommand { get; } = new RelayCommand(() => choose(PcRole.New));
}

/// <summary>Avant tout, quand PC Switch est ouvert depuis une clé USB : la retirer en plein transfert arrêterait tout.</summary>
public sealed class FromKeyViewModel : PageViewModel
{
    private readonly IRelocation _relocation;
    private string? _problem;
    private bool _isCopying;

    /// <param name="done">La copie est prête : ce programme peut se fermer, elle prendra la suite.</param>
    /// <param name="stay">Continuer sans copier.</param>
    public FromKeyViewModel(IRelocation relocation, Action done, Action stay)
    {
        _relocation = relocation;
        CopyCommand = new AsyncCommand(async () => { if (await CopyAsync()) done(); });
        StayCommand = new RelayCommand(stay, () => !IsCopying);
    }

    public override bool ShowsBand => false;
    public AsyncCommand CopyCommand { get; }
    public RelayCommand StayCommand { get; }

    public string Lead => _relocation.Place == ProgramPlace.Network
        ? "Il est ouvert depuis un autre ordinateur du réseau. Si cet ordinateur s'éteint pendant le transfert, tout s'arrête."
        : "Il est ouvert depuis une clé USB ou un disque externe. Si on le débranche pendant le transfert, tout s'arrête.";

    public string CopyText => IsCopying ? "Copie en cours…" : "Copier sur le Bureau";

    /// <summary>Pourquoi la copie n'a pas réussi. Null tant que tout va bien.</summary>
    public string? Problem
    {
        get => _problem;
        private set => Set(ref _problem, value);
    }

    private bool IsCopying
    {
        get => _isCopying;
        set
        {
            if (!Set(ref _isCopying, value)) return;
            Raise(nameof(CopyText));
            StayCommand.Refresh();
        }
    }

    private async Task<bool> CopyAsync()
    {
        IsCopying = true;
        Problem = null;
        try
        {
            await _relocation.CopyAsync();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Copie de PC Switch sur ce PC", e);
            Problem = (IoErrors.IsDiskFull(e) ? "Il n'y a plus assez de place sur ce PC. " : "La copie n'a pas réussi. ")
                      + "Vous pouvez réessayer, ou continuer sans copier.";
            return false;
        }
        finally
        {
            IsCopying = false;
        }
    }
}

/// <summary>Courte attente au démarrage, quand un transfert enregistré est retrouvé.</summary>
public sealed class LoadingViewModel(string text) : PageViewModel
{
    public string Text { get; } = text;
}

/// <summary>Problème qui empêche d'avancer, avec ce que l'utilisateur peut y faire.</summary>
public sealed class TroubleViewModel(string title, string text, string action, Action retry, Action? back = null) : PageViewModel
{
    public string Title { get; } = title;
    public string Text { get; } = text;
    public string ActionText { get; } = action;
    public ICommand RetryCommand { get; } = new RelayCommand(retry);
    public ICommand? BackCommand { get; } = back is null ? null : new RelayCommand(back);
}

public enum FirewallStep { Explain, Asking, Refused, BlocksEverything }

/// <summary>Écran 2, sur le nouveau PC : explique la question que Windows va poser, avant qu'il la pose.</summary>
public sealed class FirewallViewModel : PageViewModel
{
    private readonly AppEnvironment _env;
    private readonly Action _next;
    private FirewallStep _step;

    public FirewallViewModel(AppEnvironment env, FirewallStatus status, Action next, Action back)
    {
        _env = env;
        _next = next;
        _step = status == FirewallStatus.BlocksEverything ? FirewallStep.BlocksEverything : FirewallStep.Explain;
        AllowCommand = new AsyncCommand(AllowAsync);
        SkipCommand = new RelayCommand(next);
        CheckAgainCommand = new RelayCommand(CheckAgain);
        BackCommand = new RelayCommand(back);
    }

    public ICommand AllowCommand { get; }
    public ICommand SkipCommand { get; }
    public ICommand CheckAgainCommand { get; }
    public ICommand BackCommand { get; }

    public FirewallStep Step
    {
        get => _step;
        private set
        {
            if (Set(ref _step, value)) Raise(nameof(Title), nameof(Lead), nameof(IsBlocked), nameof(CanAllow), nameof(IsRefused));
        }
    }

    public bool IsBlocked => Step == FirewallStep.BlocksEverything;
    public bool IsRefused => Step == FirewallStep.Refused;
    public bool CanAllow => !IsBlocked;

    public string Title => Step switch
    {
        FirewallStep.BlocksEverything => "Windows refuse toutes les connexions",
        FirewallStep.Asking => "Répondez « Oui » à Windows",
        FirewallStep.Refused => "L'autorisation n'a pas été donnée",
        _ => "Windows va vous demander une autorisation",
    };

    public string Lead => Step switch
    {
        FirewallStep.BlocksEverything => "Sa protection réseau est réglée au maximum : votre ancien PC ne pourra pas parler à celui-ci.",
        FirewallStep.Asking => "Une fenêtre de Windows s'est ouverte. Si vous ne la voyez pas, regardez dans la barre en bas de l'écran.",
        FirewallStep.Refused => "Sans elle, l'ancien PC risque de ne pas trouver celui-ci. Vous pouvez réessayer.",
        _ => "Elle permet à votre ancien PC de parler à celui-ci. C'est la seule que PC Switch demande.",
    };

    private async Task AllowAsync()
    {
        Step = FirewallStep.Asking;
        if (await _env.Firewall.OpenAsync()) _next();
        else Step = FirewallStep.Refused;
    }

    private void CheckAgain()
    {
        var status = _env.Firewall.Check();
        if (status == FirewallStatus.BlocksEverything) return;
        if (status == FirewallStatus.NeedsRule) Step = FirewallStep.Explain;
        else _next();
    }
}

/// <summary>Sur le nouveau PC : la suite se passe devant l'ancien. En attendant, on peut y préparer Steam.</summary>
public sealed class WaitViewModel : PageViewModel
{
    /// <summary>Page officielle, où se trouve le bouton d'installation.</summary>
    private const string SteamPage = "https://store.steampowered.com/about/";

    private bool _isConnected = true, _oldPcHasGames;

    public WaitViewModel(AppEnvironment env, ICommand stop)
    {
        StopCommand = stop;
        Steam = Own(new SteamWatch(env, "Fermez-le pour pouvoir copier les jeux de l'ancien PC.", () => Raise(nameof(NeedsSteam), nameof(SteamIsOpen))));
        InstallSteamCommand = new RelayCommand(() => env.Dialogs.Open(SteamPage));
    }

    public ICommand StopCommand { get; }
    public ICommand InstallSteamCommand { get; }
    public SteamWatch Steam { get; }

    public bool IsConnected
    {
        get => _isConnected;
        set => Set(ref _isConnected, value);
    }

    /// <summary>L'ancien PC a des jeux Steam : cela ne concerne pas les autres.</summary>
    public bool OldPcHasGames
    {
        get => _oldPcHasGames;
        set
        {
            if (Set(ref _oldPcHasGames, value)) Raise(nameof(NeedsSteam), nameof(SteamIsOpen));
        }
    }

    public bool NeedsSteam => OldPcHasGames && Steam is { IsKnown: true, IsInstalled: false };
    public bool SteamIsOpen => OldPcHasGames && Steam.IsRunning;
}

/// <summary>Dernière page : l'application peut être fermée.</summary>
public sealed class EndViewModel : PageViewModel
{
    private readonly AppEnvironment _env;
    private bool _passageOpen;

    public EndViewModel(AppEnvironment env, IShell shell, PcRole role, bool completed, bool passageOpen)
    {
        _env = env;
        _passageOpen = passageOpen;
        Role = role;
        Completed = completed;
        CloseCommand = new RelayCommand(shell.CloseWindow);
        HomeCommand = new RelayCommand(shell.GoHome);
        ClosePassageCommand = new AsyncCommand(async () => PassageOpen = !await _env.Firewall.CloseLeftoverAsync());
    }

    public PcRole Role { get; }
    public bool Completed { get; }

    /// <summary>Derniers totaux connus de l'ancien PC, pour ne pas dire « tout est là » s'il manque quelque chose.</summary>
    public Balance? Balance { get; init; }
    public bool IsOld => Role == PcRole.Old;
    public ICommand CloseCommand { get; }
    public ICommand HomeCommand { get; }
    public ICommand ClosePassageCommand { get; }

    public string Title => Completed ? "Tout est terminé" : "Le transfert est arrêté";

    public string Lead => (IsOld, Completed) switch
    {
        (true, true) when Balance is { Problems: > 0 } b => $"Vos affaires sont sur le nouveau PC, sauf {b.ProblemsText} dont le rapport donne la liste. Rien n'a été effacé sur celui-ci.",
        (true, true) => "Vos affaires sont sur le nouveau PC. Rien n'a été effacé sur celui-ci.",
        (true, false) => "Ce qui a déjà été copié reste sur le nouveau PC. Rien n'a été effacé sur celui-ci.",
        (false, true) => "Vous pouvez fermer PC Switch et profiter de votre nouveau PC.",
        (false, false) => "Ce qui a déjà été copié reste sur ce PC. Si vous recommencez, ces fichiers seront reconnus et ne seront pas recopiés.",
    };

    /// <summary>Le passage dans la protection de Windows n'a pas pu être refermé tout seul.</summary>
    public bool PassageOpen
    {
        get => _passageOpen;
        private set => Set(ref _passageOpen, value);
    }
}
