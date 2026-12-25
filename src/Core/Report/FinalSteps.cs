using System.Text.Json;
using PcSwitch.Core.Extras;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Software;

namespace PcSwitch.Core.Report;

/// <summary>
/// Ce qui se passe sur le nouveau PC une fois les fichiers copiés : fond d'écran, logiciels, rapport. Tout est noté dans
/// le journal, pour que fermer l'application avant la fin ne fasse rien perdre ni rien refaire.
/// </summary>
public sealed class FinalSteps(TransferJournal journal)
{
    private const string SoftwareKey = "logiciels", SoftwareDoneKey = "logiciels_faits", WallpaperKey = "fond", WallpaperDoneKey = "fond_fait", ReportKey = "rapport";

    /// <summary>Note au départ ce que l'ancien PC a envoyé, une fois contrôlé.</summary>
    public void Prepare(IReadOnlyList<SoftwareEntry>? software, WallpaperStyle? wallpaper)
    {
        journal.SetMeta(SoftwareKey, JsonSerializer.Serialize(SoftwareNames.Clean(software)));
        if (wallpaper is not null) journal.SetMeta(WallpaperKey, JsonSerializer.Serialize(wallpaper.Checked()));
    }

    /// <summary>Logiciels de l'ancien PC. Vide si leur liste n'était pas cochée.</summary>
    public IReadOnlyList<SoftwareEntry> Software => Read<SoftwareEntry[]>(SoftwareKey) ?? [];

    /// <summary>Résultat des installations, ou null tant que cette étape n'est pas passée.</summary>
    public IReadOnlyList<SoftwareLine>? SoftwareResults
    {
        get => Read<SoftwareLine[]>(SoftwareDoneKey);
        set => journal.SetMeta(SoftwareDoneKey, value is null ? null : JsonSerializer.Serialize(value));
    }

    /// <summary>Rapport déjà enregistré pour ce transfert, que le suivant remplacera.</summary>
    public string? Report
    {
        get => journal.GetMeta(ReportKey);
        set => journal.SetMeta(ReportKey, value);
    }

    /// <summary>L'image de l'ancien PC est affichée. Faux si Windows a refusé, ou si le transfert s'est arrêté avant.</summary>
    public bool WallpaperApplied => journal.GetMeta(WallpaperDoneKey) == "1";

    /// <summary>Affiche le fond d'écran de l'ancien PC. Une seule fois : si l'utilisateur en change ensuite, on n'y revient pas.</summary>
    public void ApplyWallpaper(IWallpaper wallpaper)
    {
        if (Read<WallpaperStyle>(WallpaperKey) is not { } style || journal.GetMeta(WallpaperDoneKey) is not null) return;
        if (journal.ReadRoots().FirstOrDefault(r => r.Kind == RootKind.Wallpaper) is not { } root || !journal.ReadDestinations().TryGetValue(root.Id, out string? folder)) return;
        if (journal.ReadArrived(root.Id, 1) is not [var name]) return; // En erreur pour l'instant : un nouvel essai pourra l'apporter.
        bool done = wallpaper.Apply(LongPath.Strip(LongPath.Combine(folder, name)), style.Checked());
        journal.SetMeta(WallpaperDoneKey, done ? "1" : "0");
    }

    private T? Read<T>(string key) where T : class
    {
        if (journal.GetMeta(key) is not { Length: > 0 } json) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException e)
        {
            Log.Write("Note illisible dans le journal : " + key, e);
            return null;
        }
    }
}
