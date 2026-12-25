using System.Globalization;

namespace PcSwitch.Core;

/// <summary>Nombres, tailles et durées écrits en français courant.</summary>
public static class Fr
{
    public static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Espace insécable : un nombre et son unité restent sur la même ligne.</summary>
    private const string Nbsp = "\u00A0";

    public static string Number(long value) => value.ToString("N0", Culture);

    /// <summary>« 1 fichier », « 12 483 fichiers ». En français, zéro est au singulier.</summary>
    public static string Count(long value, string singular, string plural) => Number(value) + Nbsp + (Math.Abs(value) < 2 ? singular : plural);

    public static string Files(long value) => Count(value, "fichier", "fichiers");

    /// <summary>Même calcul que l'Explorateur de Windows (1 Go = 1024 Mo).</summary>
    public static string Size(long bytes)
    {
        if (bytes <= 0) return "0" + Nbsp + "Ko";
        double value = bytes / 1024.0;
        string[] units = ["Ko", "Mo", "Go", "To"];
        int unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        bool decimals = unit > 0 && value < (unit == 1 ? 10 : 100);
        return Math.Max(value, unit == 0 ? 1 : 0).ToString(decimals ? "0.#" : "N0", Culture) + Nbsp + units[unit];
    }

    public static string Speed(double bytesPerSecond) => Size((long)bytesPerSecond) + "/s";

    public static string Percent(double fraction)
    {
        // Jamais « 100 % » avant la vraie fin.
        double percent = Math.Floor(Math.Clamp(fraction, 0, 1) * 100 + 1e-9);
        return percent.ToString("0", Culture) + Nbsp + "%";
    }

    /// <summary>Durée arrondie : une précision à la seconde serait trompeuse.</summary>
    public static string Duration(TimeSpan duration)
    {
        double minutes = duration.TotalMinutes;
        if (minutes < 1) return "moins d'une minute";
        if (minutes < 59.5) return Count((long)Math.Round(minutes), "minute", "minutes");
        if (minutes < 600)
        {
            long rounded = (long)Math.Round(minutes / 5) * 5;
            long rest = rounded % 60;
            return $"{rounded / 60}{Nbsp}h" + (rest == 0 ? "" : $"{Nbsp}{rest:00}");
        }
        double hours = duration.TotalHours;
        return hours < 47.5 ? $"{Math.Round(hours):0}{Nbsp}h" : Count((long)Math.Round(hours / 24), "jour", "jours");
    }

    /// <summary>La même, là où la place manque : « 37 min ».</summary>
    public static string ShortDuration(TimeSpan duration) => duration.TotalMinutes is >= 1 and < 59.5 ? Math.Round(duration.TotalMinutes).ToString("0", Culture) + Nbsp + "min" : Duration(duration);

    /// <summary>« Documents, Images et Vidéos ».</summary>
    public static string List(IReadOnlyList<string> items, int max = 4)
    {
        if (items.Count == 0) return "";
        if (items.Count == 1) return items[0];
        if (items.Count > max) return string.Join(", ", items.Take(max - 1)) + " et " + Count(items.Count - max + 1, "autre", "autres");
        return string.Join(", ", items.Take(items.Count - 1)) + " et " + items[^1];
    }

    public static string Date(DateTime when) => when.ToString("d MMMM yyyy", Culture);
    public static string DateAndTime(DateTime when) => when.ToString("d MMMM yyyy 'à' HH'h'mm", Culture);
}
