using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PcSwitch.Core.Software;

/// <summary>Une ligne de « Applications installées », telle que Windows l'enregistre.</summary>
public sealed record UninstallEntry(string Key, string? Name)
{
    public string? Publisher { get; init; }
    public string? Version { get; init; }

    /// <summary>Marqué par son auteur comme un simple composant, absent de la liste de Windows.</summary>
    public bool IsHidden { get; init; }

    /// <summary>Mise à jour ou morceau d'un autre programme.</summary>
    public bool IsPart { get; init; }
}

/// <summary>Programmes classiques, lus dans le registre de Windows.</summary>
public static partial class InstalledPrograms
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Fabricants de pièces du PC : leurs pilotes sont propres à l'ancien PC, le nouveau a déjà les siens.</summary>
    private static readonly string[] PartMakers = ["Intel", "Advanced Micro Devices", "AMD", "NVIDIA", "Realtek", "Synaptics", "ELAN", "Qualcomm", "Dolby", "Conexant", "Broadcom", "MediaTek", "Alps"];

    public static IReadOnlyList<UninstallEntry> Read()
    {
        var found = new List<UninstallEntry>();
        ReadFrom(RegistryHive.LocalMachine, RegistryView.Registry64, found);
        ReadFrom(RegistryHive.LocalMachine, RegistryView.Registry32, found);
        ReadFrom(RegistryHive.CurrentUser, RegistryView.Default, found);
        return found;
    }

    private static void ReadFrom(RegistryHive hive, RegistryView view, List<UninstallEntry> found)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var list = root.OpenSubKey(Uninstall);
            foreach (string name in list?.GetSubKeyNames() ?? [])
            {
                using var key = list!.OpenSubKey(name);
                if (key is null) continue;
                found.Add(new UninstallEntry(name, key.GetValue("DisplayName") as string)
                {
                    Publisher = key.GetValue("Publisher") as string,
                    Version = key.GetValue("DisplayVersion") as string,
                    IsHidden = key.GetValue("SystemComponent") is 1,
                    IsPart = !string.IsNullOrEmpty(key.GetValue("ParentKeyName") as string) || !string.IsNullOrEmpty(key.GetValue("ReleaseType") as string),
                });
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Write("Lecture des programmes installés", e);
        }
    }

    /// <summary>Ceux qu'une personne reconnaîtrait : ni composants, ni mises à jour, ni pilotes, ni jeux Steam (copiés à part).</summary>
    public static IEnumerable<UninstallEntry> Recognizable(IEnumerable<UninstallEntry> entries) => entries.Where(e =>
        !string.IsNullOrWhiteSpace(e.Name) && !e.IsHidden && !e.IsPart
        && !e.Key.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase)
        && e.Publisher is not @"Google\Chrome"
        && !Component().IsMatch(e.Name)
        && !(Driver().IsMatch(e.Name) && PartMakers.Any(m => $"{e.Publisher} {e.Name}".Contains(m, StringComparison.OrdinalIgnoreCase))));

    [GeneratedRegex("""
        ^(Microsoft\ Visual\ C\+\+\ .*(Redistributable|Runtime|Debug)
        |Microsoft\ (ASP\.)?\.?NET\b|Microsoft\ Windows\ Desktop\ Runtime|Microsoft\ Visual\ Studio\ 2010\ Tools\ for\ Office\ Runtime
        |Microsoft\ Edge(\ Update|\ WebView2.*)?$|Microsoft\ OneDrive$|Microsoft\ GameInput|Microsoft\ XNA\ Framework
        |Microsoft\ Update\ Health\ Tools|Update\ for\ |(Security\ )?Update\ KB|Windows\ Driver\ Package\ -\ |Windows\ SDK\ |Package\ de\ pilotes\ Windows\ -\ 
        |Windows\ (PC\ Health\ Check|.*Update\ Assistant|.*Installation\ Assistant)|Assistant\ (Mise\ à\ jour|d.installation)\ .*Windows|Contrôle\ d.intégrité\ du\ PC\ Windows
        |Vulkan\ Run\ Time|OpenAL$|DirectX\b)
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Component();

    [GeneratedRegex(@"\b(drivers?|pilotes?|chipset|firmware|serial io|management engine|rapid storage|physx|frameview|hd audio|high definition audio|graphics software|wireless|bluetooth|touchpad)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Driver();
}

/// <summary>Composants que winget connaît, mais qui viennent avec Windows ou avec les logiciels qui en ont besoin.</summary>
public static class WingetComponents
{
    private static readonly string[] Families =
    [
        "Microsoft.VCRedist.", "Microsoft.VCLibs.", "Microsoft.DotNet.", "Microsoft.WindowsAppRuntime.", "Microsoft.UI.Xaml.", "Microsoft.XNARedist", "Microsoft.VSTOR", "Microsoft.DirectX",
    ];

    private static readonly HashSet<string> Exact = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.Edge", "Microsoft.EdgeWebView2Runtime", "Microsoft.OneDrive", "Microsoft.AppInstaller", "Microsoft.GameInput", "Microsoft.WindowsAppRuntime", "Nvidia.PhysX", "OpenAL.OpenAL", "KhronosGroup.VulkanRT",
    };

    public static bool Contains(string id) => Exact.Contains(id) || Families.Any(f => id.StartsWith(f, StringComparison.OrdinalIgnoreCase));
}

/// <param name="Family">Nom de famille : le même sur tous les PC.</param>
public sealed record StoreApp(string Name, string Family);

/// <summary>Applications du Microsoft Store présentes dans le menu Démarrer.</summary>
public static class StoreApps
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <summary>Raccourcis vers des sites, créés par Edge : ils reviennent avec sa synchronisation et n'ont pas de page dans le Store.</summary>
    private const string EdgeSites = "_pd8mbgmqs65xy";

    /// <summary>Applications livrées avec Windows, ou propres au matériel de l'ancien PC.</summary>
    private static readonly string[] BuiltIn =
    [
        "Microsoft.3DBuilder", "Microsoft.549981C3F5F10", "Microsoft.AAD", "Microsoft.Advertising", "Microsoft.AV1", "Microsoft.Bing", "Microsoft.Copilot", "Microsoft.DesktopAppInstaller", "Microsoft.GamingApp", "Microsoft.GetHelp",
        "Microsoft.Getstarted", "Microsoft.HEIF", "Microsoft.HEVC", "Microsoft.LanguageExperiencePack", "Microsoft.Messaging", "Microsoft.Microsoft3DViewer", "Microsoft.MicrosoftEdge", "Microsoft.MicrosoftOfficeHub", "Microsoft.MixedReality",
        "Microsoft.MPEG2", "Microsoft.MSPaint", "Microsoft.OneConnect", "Microsoft.OneDriveSync", "Microsoft.OutlookForWindows", "Microsoft.Paint", "Microsoft.People", "Microsoft.PowerAutomateDesktop", "Microsoft.Print3D", "Microsoft.RawImage",
        "Microsoft.ScreenSketch", "Microsoft.SecHealthUI", "Microsoft.StartExperiencesApp", "Microsoft.StorePurchaseApp", "Microsoft.VP9", "Microsoft.Wallet", "Microsoft.WebMedia", "Microsoft.Webp", "Microsoft.Windows", "Microsoft.Xbox",
        "Microsoft.YourPhone", "Microsoft.Zune", "MicrosoftCorporationII.MicrosoftFamily", "MicrosoftCorporationII.QuickAssist", "MicrosoftWindows.", "Windows.", "MSTeams", "Clipchamp.Clipchamp",
        "AppUp.Intel", "NVIDIACorp.NVIDIAControlPanel", "RealtekSemiconductorCorp.", "DolbyLaboratories.", "AdvancedMicroDevicesInc-2.", "SynapticsIncorporated.",
    ];

    public static bool IsBuiltIn(string family) => BuiltIn.Any(prefix => family.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) && !family.StartsWith("Microsoft.WindowsTerminal", StringComparison.OrdinalIgnoreCase);

    /// <summary>A-t-elle une page dans le Microsoft Store ?</summary>
    public static bool HasStorePage(string family) => !family.EndsWith(EdgeSites, StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<StoreApp> Read()
    {
        IReadOnlyList<StoreApp> found = [];
        // L'Explorateur ne répond bien que sur un fil de ce type.
        var thread = new Thread(() =>
        {
            try
            {
                found = ReadStartMenu();
            }
            catch (Exception e)
            {
                Log.Write("Lecture des applications du Store", e);
            }
        }) { IsBackground = true, Name = "PC Switch - applications" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(Limit)) Log.Write("Applications du Store : pas de réponse de Windows.");
        return found;
    }

    private static List<StoreApp> ReadStartMenu()
    {
        var found = new List<StoreApp>();
        var type = Type.GetTypeFromProgID("Shell.Application");
        if (type is null || Activator.CreateInstance(type) is not { } instance) return found;
        try
        {
            dynamic shell = instance;
            dynamic? folder = shell.NameSpace("shell:AppsFolder");
            if (folder is null) return found;
            foreach (dynamic item in folder.Items())
            {
                // « Famille!Application » : seules les applications du Store ont cette forme.
                if (item.Path is string path && path.IndexOf('!') is > 0 and var mark && SoftwareNames.IsStoreFamily(path[..mark]) && item.Name is string { Length: > 0 } name)
                    found.Add(new StoreApp(name, path[..mark]));
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(instance);
        }
        return found;
    }
}
