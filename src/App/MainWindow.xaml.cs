using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using PcSwitch.App.Controls;
using PcSwitch.App.Services;
using PcSwitch.App.ViewModels;

namespace PcSwitch.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _main;
    private readonly Themes _themes;
    private IInputElement? _focusBeforeDialog;

    public MainWindow(MainViewModel main, Themes themes)
    {
        _main = main;
        _themes = themes;
        InitializeComponent();
        Title = AppVersion.Title; // Les deux PC doivent avoir le même programme : cela se vérifie d'un coup d'œil.
        DataContext = main;

        // Sur un petit écran, la fenêtre se fait plus petite que prévu plutôt que de dépasser.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);

        SizeChanged += (_, e) => Ui.SetIsCompact(this, e.NewSize.Height < 660);
        main.CloseRequested += Close;
        main.PropertyChanged += OnMainChanged;
        main.Band.PropertyChanged += (_, _) => ShowInTaskbarProgress();
        themes.Changed += OnThemeChanged;
        OnThemeChanged();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _themes.Dress(this);
    }

    private void OnThemeClick(object sender, RoutedEventArgs e) => _themes.Toggle();

    private void OnThemeChanged()
    {
        string text = _themes.IsDark ? "Passer au thème clair" : "Passer au thème sombre";
        ThemeButton.Content = _themes.IsDark ? Icons.Sun : Icons.Moon;
        ThemeButton.ToolTip = text;
        AutomationProperties.SetName(ThemeButton, text);
        ThemeButton.Visibility = SystemParameters.HighContrast ? Visibility.Collapsed : Visibility.Visible;
        _themes.Dress(this);
    }

    /// <summary>Pendant une question, le clavier ne doit pas atteindre la page restée dessous.</summary>
    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.Dialog)) return;
        bool asking = _main.Dialog is not null;
        KeyboardNavigation.SetTabNavigation(Body, asking ? KeyboardNavigationMode.None : KeyboardNavigationMode.Continue);
        Body.IsHitTestVisible = !asking;
        if (asking) _focusBeforeDialog = Keyboard.FocusedElement;
        else _focusBeforeDialog?.Focus();
    }

    private void ShowInTaskbarProgress()
    {
        var band = _main.Band;
        TaskbarItemInfo.ProgressState = !band.IsLarge || band.State == LinkState.Done ? TaskbarItemProgressState.None
            : band.IsMoving ? TaskbarItemProgressState.Normal : TaskbarItemProgressState.Paused;
    }

    public void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        SetForeground(new WindowInteropHelper(this).Handle);
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SetForeground(nint window);

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _main.CanCloseNow) return;
        e.Cancel = true;
        // Pas tout de suite : une fenêtre ne peut pas être fermée pendant qu'elle traite sa propre fermeture.
        Dispatcher.BeginInvoke(CloseWhenReady);
    }

    private async void CloseWhenReady() => await _main.CloseAsync();
}
