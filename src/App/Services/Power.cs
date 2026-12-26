using System.ComponentModel;
using System.Runtime.InteropServices;
using PcSwitch.Core;

namespace PcSwitch.App.Services;

/// <summary>
/// Empêche la mise en veille automatique pendant un transfert. La demande disparaît toute seule si l'application s'arrête :
/// aucun réglage de Windows n'est modifié.
/// </summary>
public sealed partial class KeepAwake : IDisposable
{
    private const uint SimpleReason = 1;
    private const int SystemRequired = 1, ExecutionRequired = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version, Flags;
        public nint Reason;
    }

    private nint _request;

    public KeepAwake(string reason)
    {
        nint text = Marshal.StringToHGlobalUni(reason);
        try
        {
            var context = new ReasonContext { Version = 0, Flags = SimpleReason, Reason = text };
            _request = PowerCreateRequest(in context);
        }
        finally
        {
            Marshal.FreeHGlobal(text);
        }
        if (_request is 0 or -1)
        {
            Log.Write("Maintien en éveil", new Win32Exception());
            _request = 0;
            return;
        }
        if (!PowerSetRequest(_request, SystemRequired)) Log.Write("Maintien en éveil", new Win32Exception());
        PowerSetRequest(_request, ExecutionRequired); // Portables récents : l'application continue écran éteint.
    }

    public void Dispose()
    {
        nint request = Interlocked.Exchange(ref _request, 0);
        if (request == 0) return;
        PowerClearRequest(request, SystemRequired);
        PowerClearRequest(request, ExecutionRequired);
        CloseHandle(request);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint PowerCreateRequest(in ReasonContext context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerSetRequest(nint request, int type);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerClearRequest(nint request, int type);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}

public static partial class PowerStatus
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLine, BatteryFlag, BatteryPercent, SaverOn;
        public int LifeSeconds, FullLifeSeconds;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus status);

    public static PowerState Read()
    {
        const byte noBattery = 128, unknown = 255;
        if (!GetSystemPowerStatus(out var s)) return default;
        bool battery = s.BatteryFlag != unknown && (s.BatteryFlag & noBattery) == 0;
        return new PowerState(battery, battery && s.AcLine == 0);
    }
}

/// <summary>
/// Remarque que ce PC a dormi : pendant la veille, plus rien ne tourne, donc le temps « saute ». C'est la première cause
/// de liaison coupée sur un portable, et l'autre PC ne peut pas la deviner.
/// </summary>
public sealed class SleepWatch(Func<long>? clock = null) : IDisposable
{
    private const int LookEveryMs = 2000, NotableMs = 20_000;
    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private readonly Lock _gate = new();
    private Timer? _timer;
    private long _seen;
    private (TimeSpan Duration, long EndedAt)? _last;

    public void Start()
    {
        Look();
        _timer = new Timer(_ => Look(), null, LookEveryMs, LookEveryMs);
    }

    internal void Look()
    {
        lock (_gate)
        {
            long now = _clock(), gap = now - _seen;
            bool slept = _seen != 0 && gap > NotableMs;
            _seen = now;
            if (!slept) return;
            _last = (TimeSpan.FromMilliseconds(gap), now);
            Log.Write($"Ce PC a dormi pendant {gap / 1000} s");
        }
    }

    /// <summary>Durée de la dernière veille, si elle s'est terminée il y a moins de <paramref name="within"/>.</summary>
    public TimeSpan? Recent(TimeSpan within)
    {
        lock (_gate) return _last is { } last && _clock() - last.EndedAt < within.TotalMilliseconds ? last.Duration : null;
    }

    public void Dispose() => _timer?.Dispose();
}

/// <summary>
/// Demande à Windows de rouvrir PC Switch après un redémarrage automatique (mise à jour de nuit), avec son propre mécanisme :
/// rien n'est inscrit au démarrage, et la demande s'annule quand l'application se ferme.
/// </summary>
public static partial class RestartWithWindows
{
    private const uint NotAfterCrash = 1, NotAfterHang = 2;

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string? commandLine, uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial int UnregisterApplicationRestart();

    /// <summary>Donné par Windows au redémarrage : la reprise doit se faire sans attendre de réponse.</summary>
    public const string Argument = "--reprise";

    public static void Enable() => RegisterApplicationRestart(Argument, NotAfterCrash | NotAfterHang);
    public static void Disable() => UnregisterApplicationRestart();
}
