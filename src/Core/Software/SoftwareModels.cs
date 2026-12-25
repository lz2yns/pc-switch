using System.Text.RegularExpressions;

namespace PcSwitch.Core.Software;

/// <summary>Un logiciel de l'ancien PC. Sans identifiant winget, il est à réinstaller à la main.</summary>
public sealed record SoftwareEntry(string Name, string? Publisher, string? Version, string? WingetId)
{
    /// <summary>Application du Microsoft Store : sa page peut être ouverte directement.</summary>
    public string? StoreFamily { get; init; }
}

/// <param name="IsAutomatic">Faux si l'ancien PC n'a pas su dire lesquels s'installent tout seuls.</param>
public sealed record SoftwareList(IReadOnlyList<SoftwareEntry> Entries, bool IsAutomatic);

/// <summary>Ce qui est déjà présent sur un PC, sous les trois noms possibles d'un logiciel.</summary>
public sealed record InstalledSoftware(IReadOnlySet<string> WingetIds, IReadOnlySet<string> NameKeys, IReadOnlySet<string> StoreFamilies)
{
    public static readonly InstalledSoftware Nothing = new(new HashSet<string>(), new HashSet<string>(), new HashSet<string>());

    public bool Has(SoftwareEntry software) =>
        // Si winget n'a rien dit, il reste le nom.
        software.WingetId is { } id && WingetIds.Count > 0 ? WingetIds.Contains(id)
        : software.StoreFamily is { } family ? StoreFamilies.Contains(family)
        : NameKeys.Contains(SoftwareNames.Key(software.Name));
}

public enum InstallOutcome
{
    Installed,
    AlreadyInstalled,

    /// <summary>Installé, mais Windows devra redémarrer pour terminer.</summary>
    InstalledNeedsRestart,

    /// <summary>L'utilisateur a refusé la demande de Windows, ou fermé l'installation.</summary>
    Refused,
    NotFound,
    NoInternet,
    Failed,
    Cancelled,

    /// <summary>Le logiciel est ouvert sur ce PC : il faut le fermer avant.</summary>
    InUse,

    /// <summary>Une autre installation est en cours dans Windows.</summary>
    Busy,
    DiskFull,

    /// <summary>Interdit par les réglages de ce PC.</summary>
    Blocked,

    /// <summary>Windows doit d'abord redémarrer.</summary>
    NeedsRestartFirst,

    /// <summary>L'utilisateur n'a pas voulu attendre : l'installation continue sans PC Switch.</summary>
    LeftRunning,
}

/// <param name="Code">Code technique, gardé pour le rapport en cas d'échec.</param>
public sealed record InstallResult(InstallOutcome Outcome, string? Code = null)
{
    public bool IsSuccess => Outcome is InstallOutcome.Installed or InstallOutcome.AlreadyInstalled or InstallOutcome.InstalledNeedsRestart;
}

/// <summary>Dresse la liste des logiciels de ce PC (l'ancien).</summary>
public interface ISoftwareLister
{
    Task<SoftwareList> ListAsync(CancellationToken ct);
}

/// <summary>Installe des logiciels sur ce PC (le nouveau).</summary>
public interface ISoftwareInstaller
{
    /// <summary>L'installation automatique est-elle possible sur ce PC ?</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct);

    /// <summary>Logiciels déjà présents.</summary>
    Task<InstalledSoftware> FindInstalledAsync(CancellationToken ct);

    /// <summary>Ce PC est-il relié à Internet, d'après Windows ?</summary>
    bool HasInternet();

    /// <summary>Installe un logiciel et attend la fin. Annuler ne fait qu'arrêter l'attente : une installation commencée n'est jamais coupée.</summary>
    Task<InstallResult> InstallAsync(SoftwareEntry software, CancellationToken ct);
}

/// <summary>Noms de logiciels : comparaison et contrôle de ce qui vient de l'autre PC.</summary>
public static partial class SoftwareNames
{
    private const int MaxName = 150;
    public const int MaxEntries = 3000;

    /// <summary>« 7-Zip 24.08 (x64) » et « 7-Zip 23.01 » désignent le même logiciel.</summary>
    public static string Key(string name)
    {
        string text = Architecture().Replace(Parentheses().Replace(name, " "), " ");
        text = Spaces().Replace(VersionNumber().Replace(text, " "), " ").Trim(' ', '-', ',', '.');
        return (text.Length == 0 ? name.Trim() : text).ToLowerInvariant();
    }

    /// <summary>Nom convenable à défaut de mieux : « Mozilla.Firefox » devient « Firefox ».</summary>
    public static string FromWingetId(string id) => id.IndexOf('.') is > 0 and var dot ? id[(dot + 1)..].Replace('.', ' ') : id;

    /// <summary>Identifiant winget : « Éditeur.Produit », sans rien qui puisse passer pour une option de commande.</summary>
    public static bool IsWingetId(string? id)
    {
        if (id is null || id.Length is < 3 or > 128 || !char.IsLetterOrDigit(id[0])) return false;
        string[] parts = id.Split('.');
        return parts.Length is >= 2 and <= 9 && parts.All(p => p.Length is > 0 and <= 40 && p.All(c => char.IsLetterOrDigit(c) || c is '-' or '+' or '_' or '&' or '!' or '#' or '@' or '(' or ')'));
    }

    /// <summary>Nom de famille d'une application du Store : « Nom_13caractères ».</summary>
    public static bool IsStoreFamily(string? family) => family is not null && StoreFamily().IsMatch(family);

    /// <summary>Contrôle une liste reçue de l'autre PC : noms nettoyés, identifiants douteux écartés (le logiciel reste à installer à la main).</summary>
    public static IReadOnlyList<SoftwareEntry> Clean(IReadOnlyList<SoftwareEntry>? received) =>
    [
        .. (received ?? []).Where(e => e is not null).Take(MaxEntries).Select(e => new SoftwareEntry(CleanText(e.Name) ?? "Logiciel sans nom", CleanText(e.Publisher), CleanText(e.Version), IsWingetId(e.WingetId) ? e.WingetId : null)
        {
            StoreFamily = IsStoreFamily(e.StoreFamily) ? e.StoreFamily : null,
        }),
    ];

    private static string? CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // Caractères de contrôle et d'inversion du sens de lecture : ils pourraient faire passer un nom pour un autre.
        string kept = new([.. text.Where(c => !char.IsControl(c) && !char.IsSurrogate(c) && c is not ('\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))).Take(MaxName)]);
        return string.IsNullOrWhiteSpace(kept) ? null : kept.Trim();
    }

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex Parentheses();

    [GeneratedRegex(@"\b(x64|x86|amd64|arm64|64[- ]?bits?|32[- ]?bits?|version|édition|edition)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Architecture();

    /// <summary>Seulement les numéros à points : « 2019 » dans « Office 2019 » fait partie du nom.</summary>
    [GeneratedRegex(@"(?<![\w.])v?\d+(\.\d+)+[a-z]?(?![\w.])", RegexOptions.IgnoreCase)]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-]{2,49}_[a-z0-9]{13}$", RegexOptions.CultureInvariant)]
    private static partial Regex StoreFamily();
}
