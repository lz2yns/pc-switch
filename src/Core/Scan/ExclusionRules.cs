using System.Collections.Frozen;
using System.Text.RegularExpressions;
using PcSwitch.Core.IO;

namespace PcSwitch.Core.Scan;

/// <summary>Emplacements propres à ce PC, à ne jamais copier.</summary>
public sealed record SystemLocations
{
    public IReadOnlyList<string> Windows { get; init; } = [];
    public IReadOnlyList<string> Programs { get; init; } = [];
    public IReadOnlyList<string> Temporary { get; init; } = [];
    public IReadOnlyList<string> ProgramSettings { get; init; } = [];

    public static SystemLocations OfThisPc(IKnownFolders folders)
    {
        static IReadOnlyList<string> Keep(params string?[] paths) =>
            [.. paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => LongPath.Normalize(p!)).Distinct(StringComparer.OrdinalIgnoreCase)];

        string? local = folders.Find(KnownFolder.LocalAppData);
        return new SystemLocations
        {
            Windows = Keep(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                           Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
            Programs = Keep(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)),
            Temporary = Keep(Path.GetTempPath()),
            ProgramSettings = Keep(local is null ? null : Path.GetDirectoryName(local)),
        };
    }
}

/// <summary>
/// Décide de ce qui ne doit pas être copié. Principe : on n'écarte que ce qui est sans ambiguïté un élément
/// de Windows, un programme installé ou un fichier provisoire. Dans le doute, on copie.
/// Tout élément écarté est noté avec sa raison et apparaît dans le rapport.
/// </summary>
public sealed partial class ExclusionRules
{
    /// <summary>Dossiers écartés seulement à la racine d'un disque.</summary>
    private static readonly Dictionary<string, Reason> AtVolumeRoot = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Program Files"] = Reason.InstalledProgram,
        ["Program Files (x86)"] = Reason.InstalledProgram,
        ["Program Files (Arm)"] = Reason.InstalledProgram,
        ["ProgramData"] = Reason.SystemFolder,
        ["Recovery"] = Reason.SystemFolder,
        ["PerfLogs"] = Reason.SystemFolder,
        ["Windows.old"] = Reason.SystemFolder,
        ["$WINDOWS.~BT"] = Reason.SystemFolder,
        ["$WINDOWS.~WS"] = Reason.SystemFolder,
        ["$WinREAgent"] = Reason.SystemFolder,
        ["$SysReset"] = Reason.SystemFolder,
        ["$GetCurrent"] = Reason.SystemFolder,
        ["Config.Msi"] = Reason.SystemFolder,
        ["MSOCache"] = Reason.SystemFolder,
        ["OneDriveTemp"] = Reason.Temporary,
    };

    /// <summary>Dossiers écartés où qu'ils soient : leur nom ne peut pas désigner autre chose.</summary>
    private static readonly Dictionary<string, Reason> Anywhere = new(StringComparer.OrdinalIgnoreCase)
    {
        ["$RECYCLE.BIN"] = Reason.RecycleBin,
        ["RECYCLER"] = Reason.RecycleBin,
        ["System Volume Information"] = Reason.SystemFolder,
        ["INetCache"] = Reason.Cache,
        ["Temporary Internet Files"] = Reason.Cache,
        ["__pycache__"] = Reason.Cache,
    };

    /// <summary>Dossiers de travail de Steam, reconnus à leur parent « steamapps ».</summary>
    private static readonly Dictionary<string, Reason> InSteamApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["downloading"] = Reason.Temporary,
        ["temp"] = Reason.Temporary,
        ["shadercache"] = Reason.Cache,
    };

    private static readonly HashSet<string> SystemFilesAtVolumeRoot = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "DumpStack.log", "DumpStack.log.tmp", "bootmgr", "BOOTNXT", "BOOTSECT.BAK",
    };

    private static readonly HashSet<string> SystemFilesAnywhere = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "Thumbs.db", "ehthumbs.db", "ehthumbs_vista.db",
    };

    private readonly Dictionary<string, Reason> _exact = new(StringComparer.OrdinalIgnoreCase);

    public ExclusionRules(SystemLocations locations, IEnumerable<string>? ownFolders = null)
    {
        foreach (string path in locations.Temporary) _exact[path] = Reason.Temporary;
        foreach (string path in locations.ProgramSettings) _exact[path] = Reason.ProgramSettings;
        foreach (string path in locations.Programs) _exact[path] = Reason.InstalledProgram;
        foreach (string path in locations.Windows) _exact[path] = Reason.SystemFolder;
        foreach (string path in ownFolders ?? []) _exact[LongPath.Normalize(path)] = Reason.Temporary;
    }

    private volatile FrozenSet<string> _categories = [];

    /// <summary>Dossiers et fichiers proposés à part : ne pas les compter deux fois. Peut changer pendant une analyse.</summary>
    public void SetCategories(IEnumerable<string> paths) => _categories = paths.Select(LongPath.Normalize).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <param name="own">Vrai pour un emplacement que l'ensemble analysé a lui-même réservé.</param>
    public Reason CheckDirectory(string fullPath, string name, bool own = false)
    {
        if (!own && _categories.Contains(fullPath)) return Reason.CoveredElsewhere;
        if (_exact.TryGetValue(fullPath, out var exact)) return exact;
        if (Anywhere.TryGetValue(name, out var anywhere)) return anywhere;
        if (InSteamApps.TryGetValue(name, out var steam) && LongPath.NameOf(LongPath.DirectoryOf(fullPath)).Equals("steamapps", StringComparison.OrdinalIgnoreCase)) return steam;
        if (IsAtVolumeRoot(fullPath, name))
        {
            if (AtVolumeRoot.TryGetValue(name, out var reason)) return reason;
            // Un dossier « Windows » n'est écarté que s'il contient vraiment un Windows.
            if (name.Equals("Windows", StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(LongPath.Extend(LongPath.Combine(fullPath, "System32")))) return Reason.SystemFolder;
        }
        return AppDataOfAnyProfile().IsMatch(fullPath) ? Reason.ProgramSettings : Reason.None;
    }

    public Reason CheckFile(string fullPath, string name, bool own = false)
    {
        if (!own && _categories.Contains(fullPath)) return Reason.CoveredElsewhere;
        if (SystemFilesAnywhere.Contains(name)) return Reason.SystemFile;
        if (name.StartsWith("~$", StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return Reason.Temporary;
        if (PartialNames.IsPartial(name)) return Reason.Temporary;
        if (IsAtVolumeRoot(fullPath, name) && SystemFilesAtVolumeRoot.Contains(name)) return Reason.SystemFile;
        if (name.StartsWith("ntuser.", StringComparison.OrdinalIgnoreCase) && RegistryOfAnyProfile().IsMatch(fullPath)) return Reason.SystemFile;
        return Reason.None;
    }

    /// <summary>
    /// Raison de refuser un dossier choisi à la main (dossier de Windows ou de programmes), ou None s'il est acceptable.
    /// </summary>
    public Reason CheckChosenFolder(string path)
    {
        string current = LongPath.Normalize(path);
        while (!LongPath.IsVolumeRoot(current))
        {
            string name = Path.GetFileName(current);
            if (_exact.TryGetValue(current, out var exact) && exact is Reason.SystemFolder or Reason.InstalledProgram or Reason.Temporary) return exact;
            if (Anywhere.TryGetValue(name, out var anywhere)) return anywhere;
            if (IsAtVolumeRoot(current, name) && AtVolumeRoot.TryGetValue(name, out var root)) return root;
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent)) break;
            current = parent;
        }
        return Reason.None;
    }

    private static bool IsAtVolumeRoot(string fullPath, string name) => fullPath.Length == 3 + name.Length && fullPath[1] == ':' && fullPath[2] == '\\';

    [GeneratedRegex(@"^[A-Za-z]:\\(Users|Utilisateurs|Documents and Settings)\\[^\\]+\\AppData$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppDataOfAnyProfile();

    [GeneratedRegex(@"^[A-Za-z]:\\(Users|Utilisateurs|Documents and Settings)\\[^\\]+\\ntuser\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RegistryOfAnyProfile();
}
