using System.Windows.Input;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;
using PcSwitch.Core;
using PcSwitch.Core.Platform;
using PcSwitch.Network.Sessions;

namespace PcSwitch.App.ViewModels;

/// <summary>Nom et version, comme dans le haut de la fenêtre : « PC Switch 1.1 ».</summary>
public static class AppVersion
{
    public static string Title { get; } = "PC Switch " + typeof(AppVersion).Assembly.GetName().Version?.ToString(2);
}

/// <summary>Une page de l'application.</summary>
public abstract class PageViewModel : ObservableObject, IDisposable
{
    private List<IDisposable>? _owned;

    /// <summary>Le bandeau des deux PC est-il affiché au-dessus de cette page ?</summary>
    public virtual bool ShowsBand => true;

    /// <summary>Pendant le transfert, le bandeau s'agrandit et porte la progression.</summary>
    public virtual bool WantsLargeBand => false;

    /// <summary>Confie un objet à la page : il sera libéré avec elle.</summary>
    protected T Own<T>(T item) where T : IDisposable
    {
        (_owned ??= []).Add(item);
        return item;
    }

    public virtual void Dispose()
    {
        foreach (var item in _owned ?? []) item.Dispose();
        _owned = null;
        GC.SuppressFinalize(this);
    }
}

/// <param name="No">Null pour une simple explication, avec un seul bouton.</param>
public sealed record Question(string Title, string Text, string Yes, string? No, bool IsRisky = false);

/// <summary>Question posée par-dessus la page, en gros caractères.</summary>
public sealed class DialogViewModel : ObservableObject
{
    private readonly TaskCompletionSource<bool> _answer = new();

    public DialogViewModel(Question question)
    {
        Question = question;
        YesCommand = new RelayCommand(() => _answer.TrySetResult(true));
        NoCommand = new RelayCommand(() => _answer.TrySetResult(false));
    }

    public Question Question { get; }
    public ICommand YesCommand { get; }
    public ICommand NoCommand { get; }
    public Task<bool> Answer => _answer.Task;
}

/// <summary>Ce que les étapes du parcours demandent à la fenêtre.</summary>
public interface IShell
{
    BandViewModel Band { get; }
    void Show(PageViewModel page);
    Task<bool> AskAsync(Question question);
    void GoHome();
    void CloseWindow();
}

/// <summary>La fenêtre : une page à la fois, le bandeau des deux PC, et parfois une question.</summary>
public sealed class MainViewModel : ObservableObject, IShell
{
    private readonly AppEnvironment _env;
    private Flow? _flow;
    private PageViewModel _page;
    private DialogViewModel? _dialog;
    private Task _leaving = Task.CompletedTask;
    private bool _closing, _confirming, _canRemoveKey, _staysOnKey;

    public MainViewModel(AppEnvironment env)
    {
        _env = env;
        _canRemoveKey = env.JustCopied;
        _page = env.Relocation is { Place: not ProgramPlace.ThisPc } relocation ? new FromKeyViewModel(relocation, CloseWindow, StayOnKey) : CreateWelcome();
    }

    private WelcomeViewModel CreateWelcome() => new(ChooseRole)
    {
        CanRemoveKey = _canRemoveKey,
        KeepKey = !_staysOnKey ? null
            : _env.Relocation!.Place == ProgramPlace.Network ? "Laissez allumé l'autre ordinateur, où se trouve PC Switch, jusqu'à la fin du transfert."
            : "Laissez la clé USB (ou le disque externe) sur ce PC jusqu'à la fin du transfert.",
    };

    private void StayOnKey()
    {
        _staysOnKey = true;
        Page = CreateWelcome();
        Start();
    }

    public BandViewModel Band { get; } = new();

    public PageViewModel Page
    {
        get => _page;
        private set
        {
            var previous = _page;
            if (!Set(ref _page, value)) return;
            Band.IsLarge = value.WantsLargeBand;
            Raise(nameof(IsBandVisible));
            previous.Dispose();
        }
    }

    public bool IsBandVisible => Page.ShowsBand;

    public DialogViewModel? Dialog
    {
        get => _dialog;
        private set => Set(ref _dialog, value);
    }

    /// <summary>La fenêtre doit se fermer.</summary>
    public event Action? CloseRequested;

    /// <summary>Reprend un transfert interrompu, ou affiche l'accueil.</summary>
    public void Start()
    {
        if (Page is FromKeyViewModel) return; // Une question d'abord.
        var saved = ProtectedFile.Load<SavedSession>(_env.Files.Association);
        if (saved is null) return;
        Log.Write("Reprise d'un transfert enregistré, côté " + (saved.Role == PcRole.New ? "nouveau PC" : "ancien PC"));
        Open(saved.Role, saved);
    }

    public void ChooseRole(PcRole role) => Open(role, null);

    private async void Open(PcRole role, SavedSession? saved)
    {
        await _leaving; // Le parcours précédent rend d'abord sa place sur le réseau et ferme ses fichiers.
        _flow = role == PcRole.New ? new NewPcFlow(_env, this) : new OldPcFlow(_env, this);
        _flow.Start(saved);
    }

    public void Show(PageViewModel page) => Page = page;

    public void GoHome()
    {
        var flow = _flow;
        _flow = null;
        Band.Clear();
        _canRemoveKey = false; // Déjà dit.
        Page = CreateWelcome();
        if (flow is null) return;
        flow.Release();
        _leaving = Task.Run(flow.Dispose);
    }

    public async Task<bool> AskAsync(Question question)
    {
        Dialog?.NoCommand.Execute(null);
        var dialog = new DialogViewModel(question);
        Dialog = dialog;
        bool answer = await dialog.Answer;
        if (Dialog == dialog) Dialog = null;
        return answer;
    }

    public void CloseWindow()
    {
        _closing = true;
        CloseRequested?.Invoke();
    }

    /// <summary>L'utilisateur ferme la fenêtre. Rend vrai si elle peut se fermer tout de suite.</summary>
    public bool CanCloseNow => _closing || _flow is null;

    public async Task CloseAsync()
    {
        if (_confirming) return; // Deuxième clic : la question est déjà affichée, ou le rangement est en cours.
        _confirming = true;
        try
        {
            if (_flow is not null && !await _flow.ConfirmCloseAsync()) return;
        }
        finally
        {
            _confirming = false;
        }
        CloseWindow();
    }

    /// <summary>Range tout avant la fin du programme.</summary>
    public void Shutdown()
    {
        Page.Dispose();
        _flow?.Release();
        _flow?.Dispose();
        _flow = null;
    }
}
