using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using PcSwitch.Core;

namespace PcSwitch.App.Mvvm;

/// <summary>Base des modèles de page : prévient l'écran quand une valeur change.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected void Raise(params ReadOnlySpan<string> names)
    {
        foreach (string name in names) Raise(name);
    }

    /// <summary>Tout est à relire.</summary>
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

public sealed class RelayCommand(Action run, Func<bool>? can = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => can?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter)) run();
    }

    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Action longue : le bouton reste inactif tant qu'elle n'est pas finie, un double-clic ne la lance pas deux fois.</summary>
public sealed class AsyncCommand(Func<Task> run, Func<bool>? can = null) : ICommand
{
    private bool _running;

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => !_running && (can?.Invoke() ?? true);
    public async void Execute(object? parameter) => await RunAsync();

    public async Task RunAsync()
    {
        if (!CanExecute(null)) return;
        _running = true;
        Refresh();
        try
        {
            await run();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            Log.Write("Action interrompue", e);
            throw;
        }
        finally
        {
            _running = false;
            Refresh();
        }
    }

    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
