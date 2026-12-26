using System.Runtime.InteropServices;
using PcSwitch.Core.IO;

namespace PcSwitch.Core.Scan;

/// <summary>Dossiers personnels demandés à Windows, jamais devinés à partir de C:\Users\nom.</summary>
public enum KnownFolder
{
    Desktop,
    Documents,
    Pictures,
    Videos,
    Music,
    Downloads,
    SavedGames,
    Profile,
    LocalAppData,
    RoamingAppData,
}

public interface IKnownFolders
{
    /// <summary>Emplacement réel du dossier, ou null s'il n'existe pas.</summary>
    string? Find(KnownFolder folder);

    /// <summary>Emplacement réel du dossier, créé au besoin.</summary>
    string FindOrCreate(KnownFolder folder);

    /// <summary>Dossiers synchronisés avec un cloud (OneDrive personnel ou professionnel).</summary>
    IReadOnlyList<string> CloudFolders { get; }
}

public static class KnownFolderExtensions
{
    /// <summary>Vrai si ce dossier est rangé dans OneDrive (« sauvegarde de dossiers » activée).</summary>
    public static bool IsInCloud(this IKnownFolders folders, string path) =>
        folders.CloudFolders.Any(cloud => LongPath.IsSameOrInside(path, cloud));
}

public sealed class WindowsKnownFolders : IKnownFolders
{
    private const uint DefaultFlags = 0;
    private const uint CreateFlag = 0x00008000;

    private static readonly Dictionary<KnownFolder, Guid> Ids = new()
    {
        [KnownFolder.Desktop] = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"),
        [KnownFolder.Documents] = new("FDD39AD0-238F-46AF-ADB4-6C85480369C7"),
        [KnownFolder.Pictures] = new("33E28130-4E1E-4676-835A-5A98395C3BC3"),
        [KnownFolder.Videos] = new("18989B1D-99B5-455B-841C-AB7C74E4DDFC"),
        [KnownFolder.Music] = new("4BD8D571-6D19-48D3-BE97-422220080E43"),
        [KnownFolder.Downloads] = new("374DE290-123F-4565-9164-39C4925E467B"),
        [KnownFolder.SavedGames] = new("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4"),
        [KnownFolder.Profile] = new("5E6C858F-0E22-4760-9AFE-EA3317B67173"),
        [KnownFolder.LocalAppData] = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091"),
        [KnownFolder.RoamingAppData] = new("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D"),
    };

    private readonly Lazy<IReadOnlyList<string>> _cloud = new(FindCloudFolders);

    public IReadOnlyList<string> CloudFolders => _cloud.Value;

    public string? Find(KnownFolder folder)
    {
        string? path = Query(folder, DefaultFlags);
        return path is not null && Directory.Exists(LongPath.Extend(path)) ? path : null;
    }

    public string FindOrCreate(KnownFolder folder) =>
        Query(folder, CreateFlag) ?? throw new DirectoryNotFoundException("Windows ne trouve pas le dossier " + folder);

    private static string? Query(KnownFolder folder, uint flags)
    {
        int result = NativeMethods.SHGetKnownFolderPath(Ids[folder], flags, IntPtr.Zero, out IntPtr text);
        try
        {
            return result == 0 ? LongPath.Normalize(Marshal.PtrToStringUni(text)!) : null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(text);
        }
    }

    private static IReadOnlyList<string> FindCloudFolders()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            Add(Environment.GetEnvironmentVariable(variable));
        try
        {
            using var accounts = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
            foreach (string name in accounts?.GetSubKeyNames() ?? [])
            {
                using var account = accounts!.OpenSubKey(name);
                Add(account?.GetValue("UserFolder") as string);
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Write("Lecture des comptes OneDrive impossible : " + e.Message);
        }
        return [.. found];

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return;
            try
            {
                found.Add(LongPath.Normalize(path));
            }
            catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
            {
                Log.Write("Dossier OneDrive ignoré", e);
            }
        }
    }
}

/// <summary>Dossiers personnels fictifs rangés sous un dossier de travail, pour faire tourner deux « PC » sur une seule machine.</summary>
public sealed class FolderSetUnder(string root) : IKnownFolders
{
    public IReadOnlyList<string> CloudFolders { get; init; } = [];

    public string? Find(KnownFolder folder)
    {
        string path = PathOf(folder);
        return Directory.Exists(LongPath.Extend(path)) ? path : null;
    }

    public string FindOrCreate(KnownFolder folder)
    {
        string path = PathOf(folder);
        Directory.CreateDirectory(LongPath.Extend(path));
        return path;
    }

    private string PathOf(KnownFolder folder)
    {
        string profile = LongPath.Normalize(root);
        return folder switch
        {
            KnownFolder.Profile => profile,
            KnownFolder.LocalAppData => Path.Combine(profile, "AppData", "Local"),
            KnownFolder.RoamingAppData => Path.Combine(profile, "AppData", "Roaming"),
            KnownFolder.SavedGames => Path.Combine(profile, "Saved Games"),
            _ => Path.Combine(profile, folder.ToString()),
        };
    }
}
