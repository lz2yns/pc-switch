using System.Windows.Input;
using PcSwitch.App.Mvvm;
using PcSwitch.App.Services;

namespace PcSwitch.App.ViewModels;

/// <summary>
/// Surveille Steam sur ce PC : il modifie ses fichiers dès qu'il est ouvert, et doit donc rester fermé pendant la copie des jeux.
/// PC Switch propose de le fermer, mais ne le fait jamais de lui-même.
/// </summary>
public sealed class SteamWatch : ObservableObject, IDisposable
{
    /// <summary>Steam met quelques secondes à se fermer. Au-delà, c'est qu'il attend une réponse de l'utilisateur.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(25);

    private readonly AppEnvironment _env;
    private readonly string _why;
    private readonly Action? _changed;
    private readonly RelayCommand _close;
    private readonly IDisposable _timer;
    private bool _isLooking, _isDisposed;
    private long _askedAt;
    private string? _text;

    /// <param name="why">Pourquoi il doit être fermé, ajouté après « Steam est ouvert sur ce PC. ».</param>
    /// <param name="changed">Appelé quand Steam s'ouvre, se ferme ou vient d'être installé.</param>
    public SteamWatch(AppEnvironment env, string why, Action? changed = null)
    {
        _env = env;
        _why = why;
        _changed = changed;
        _close = new RelayCommand(Close, () => IsRunning && !IsClosing);
        _timer = env.Ui.Every(TimeSpan.FromSeconds(2), Look);
        Look();
    }

    /// <summary>Faux tant que Steam n'a pas été trouvé sur ce PC.</summary>
    public bool IsInstalled { get; private set; }
    public bool IsRunning { get; private set; }

    /// <summary>L'état de Steam a été lu au moins une fois.</summary>
    public bool IsKnown { get; private set; }

    private bool IsClosing => _askedAt != 0 && Environment.TickCount64 - _askedAt < Patience.TotalMilliseconds;

    public ICommand CloseCommand => _close;

    /// <summary>Message à afficher, ou null si Steam est bien fermé.</summary>
    public string? Text { get => _text; private set => Set(ref _text, value); }

    private async void Look()
    {
        if (_isLooking) return;
        _isLooking = true;
        var (installed, running) = await Task.Run(() => _env.Steam.Find() is null ? (false, false) : (true, _env.Steam.IsRunning));
        _isLooking = false;
        if (_isDisposed) return;
        bool news = !IsKnown || (installed, running) != (IsInstalled, IsRunning);
        (IsInstalled, IsRunning, IsKnown) = (installed, running, true);
        if (!running) _askedAt = 0;
        Describe(news);
    }

    private void Close()
    {
        _askedAt = Environment.TickCount64;
        Describe(news: true);
        // Une petite commande part vers Steam : la fenêtre ne doit pas se figer en attendant.
        Task.Run(_env.Steam.AskToClose);
    }

    private void Describe(bool news)
    {
        string? before = Text;
        Text = !IsRunning ? null
            : IsClosing ? "Steam se ferme…"
            : _askedAt != 0 ? "Steam ne s'est pas fermé. Il attend peut-être une réponse : regardez sa fenêtre, ou cliquez avec le bouton droit sur son icône près de l'horloge, puis « Quitter »."
            : "Steam est ouvert sur ce PC. " + _why;
        _close.Refresh();
        if (news || before != Text) _changed?.Invoke();
    }

    public void Dispose()
    {
        _isDisposed = true;
        _timer.Dispose();
    }
}
