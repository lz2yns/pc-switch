using System.Globalization;
using Microsoft.Win32;

namespace PcSwitch.Core.Platform;

/// <summary>
/// Reconnaît si Windows a redémarré depuis la dernière fois. Quand seule l'application s'est arrêtée, Windows finit
/// d'écrire ce qu'elle lui a confié ; après une coupure de courant, des fichiers récents peuvent manquer ou être abîmés.
/// </summary>
public static class WindowsRun
{
    private const string BootKey = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(3);

    /// <summary>Numéro et heure de ce démarrage de Windows.</summary>
    public static string Current()
    {
        object? number = null;
        try
        {
            number = Registry.GetValue(BootKey, "BootId", null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // L'heure de démarrage suffit.
        }
        var started = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        return string.Create(CultureInfo.InvariantCulture, $"{number ?? "?"}|{started.Ticks}");
    }

    /// <summary>Vrai seulement si c'est certain : au moindre doute (horloge changée, marque illisible), les fichiers récents seront relus.</summary>
    public static bool IsSame(string? before, string now) =>
        before?.Split('|') is [var number, var time] && now.Split('|') is [var numberNow, var timeNow] && number == numberNow
        && long.TryParse(time, CultureInfo.InvariantCulture, out long a) && long.TryParse(timeNow, CultureInfo.InvariantCulture, out long b)
        && Math.Abs(a - b) <= Tolerance.Ticks;
}
