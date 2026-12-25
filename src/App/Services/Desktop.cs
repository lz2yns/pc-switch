using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PcSwitch.Core;

namespace PcSwitch.App.Services;

public sealed class WpfUi(Dispatcher dispatcher) : IUi
{
    public void Post(Action action) => dispatcher.BeginInvoke(action);

    public IDisposable Every(TimeSpan interval, Action tick)
    {
        var timer = new DispatcherTimer(interval, DispatcherPriority.Normal, (_, _) => tick(), dispatcher);
        return new Stopper(timer);
    }

    private sealed class Stopper(DispatcherTimer timer) : IDisposable
    {
        public void Dispose() => timer.Stop();
    }
}

public sealed partial class WindowsDialogs : IDialogs
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public int Size;
        public nint Window;
        public uint Flags, Count, Rate;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(in FlashInfo info);

    /// <summary>La fenêtre de l'application, une fois créée.</summary>
    public Window? Owner { get; set; }

    public string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog(Owner) == true ? dialog.FolderName : null;
    }

    public string? PickReportFile(string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Enregistrer le rapport",
            FileName = suggestedName,
            DefaultExt = ".html",
            Filter = "Page à ouvrir dans un navigateur (*.html)|*.html",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public void Open(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            Log.Write("Ouverture de " + path, e);
            MessageBox.Show(Owner!, "Windows n'arrive pas à ouvrir cet emplacement :\n" + path, "PC Switch", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    /// <summary>Fait clignoter l'icône dans la barre des tâches, sans prendre la main sur ce que fait l'utilisateur.</summary>
    public void CallAttention()
    {
        if (Owner is not { IsActive: false } window) return;
        const uint untilForeground = 12, taskbar = 2;
        FlashWindowEx(new FlashInfo { Size = Marshal.SizeOf<FlashInfo>(), Window = new WindowInteropHelper(window).Handle, Flags = untilForeground | taskbar, Count = 5 });
    }
}

/// <summary>Thème clair ou sombre : celui de Windows, sauf si l'utilisateur en choisit un autre dans l'application.</summary>
public sealed partial class Themes
{
    private const int DarkTitleBar = 20, TitleBarColor = 35;

    private readonly ResourceDictionary _resources;
    private bool? _chosen;

    public Themes(ResourceDictionary resources)
    {
        _resources = resources;
        Apply();
        SystemEvents.UserPreferenceChanged += OnWindowsChanged;
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);

    /// <summary>Un autre thème vient d'être appliqué.</summary>
    public event Action? Changed;

    public bool IsDark { get; private set; }

    /// <summary>Thème imposé, ou null pour suivre Windows.</summary>
    public bool? Chosen
    {
        get => _chosen;
        set
        {
            _chosen = value;
            Apply();
        }
    }

    public void Toggle() => Chosen = !IsDark;

    private void OnWindowsChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.Accessibility)
            Application.Current?.Dispatcher.BeginInvoke(Apply);
    }

    private static bool WindowsIsDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;

    private void Apply()
    {
        IsDark = _chosen ?? WindowsIsDark();
        string name = SystemParameters.HighContrast ? "Contrast" : IsDark ? "Dark" : "Light";
        var colors = new ResourceDictionary { Source = new Uri($"pack://application:,,,/PC Switch;component/Themes/{name}.xaml") };
        if (_resources.MergedDictionaries.Count == 0) _resources.MergedDictionaries.Add(colors);
        else _resources.MergedDictionaries[0] = colors;
        Changed?.Invoke();
    }

    /// <summary>Accorde la barre de titre de Windows avec le thème.</summary>
    public void Dress(Window window)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || SystemParameters.HighContrast) return;
        _ = DwmSetWindowAttribute(handle, DarkTitleBar, IsDark ? 1 : 0, sizeof(int));
        // Windows 11 seulement ; sans effet sur Windows 10.
        if (_resources["Bg"] is SolidColorBrush { Color: var c }) _ = DwmSetWindowAttribute(handle, TitleBarColor, c.R | c.G << 8 | c.B << 16, sizeof(int));
    }
}

/// <summary>Une seule fenêtre à la fois : un deuxième lancement ramène la première devant.</summary>
public sealed partial class SingleInstance : IDisposable
{
    private const int AnyProcess = -1;

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private RegisteredWaitHandle? _wait;

    /// <param name="folder">Dossier de travail : deux dossiers différents peuvent tourner ensemble (essais).</param>
    public SingleInstance(string folder)
    {
        string id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(folder.ToUpperInvariant())), 0, 8);
        _mutex = new Mutex(initiallyOwned: true, @"Local\PC-Switch-" + id, out bool first);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PC-Switch-montrer-" + id);
        IsFirst = first;
        if (first) return;
        AllowSetForegroundWindow(AnyProcess);
        _show.Set();
    }

    public bool IsFirst { get; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int process);

    public void Watch(Action bringToFront) => _wait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => bringToFront(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _show.Dispose();
        if (IsFirst) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
