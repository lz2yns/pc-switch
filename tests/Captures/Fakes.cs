using System.IO;
using PcSwitch.App.Services;
using PcSwitch.App.ViewModels;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Extras;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Platform;
using PcSwitch.Core.Scan;
using PcSwitch.Core.Software;
using PcSwitch.Core.Steam;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.Captures;

internal sealed class NoDialogs : IDialogs
{
    public string? PickFolder(string title) => null;
    public string? PickReportFile(string suggestedName) => null;
    public void Open(string path) { }
    public void CallAttention() { }
}

internal sealed class Nothing : IDisposable
{
    public void Dispose() { }
}

/// <summary>Un transfert figé dans l'état voulu.</summary>
internal sealed class FrozenSide : ITransferSide
{
    public TransferPhase Phase { get; init; } = TransferPhase.Copying;
    public TransferSnapshot Progress { get; init; } = new();
    public bool IsConnected { get; init; } = true;
    public LinkKind Link { get; init; } = LinkKind.Ethernet;
    public bool NeedsNewCode { get; init; }
    public bool CanCommand => IsConnected;
    public void Pause() { }
    public void Resume() { }
}

internal sealed class FakeInstaller(bool available = true) : ISoftwareInstaller, ISoftwareLister
{
    public IReadOnlyList<SoftwareEntry> Entries { get; init; } = [];
    public Task<SoftwareList> ListAsync(CancellationToken ct) => Task.FromResult(new SoftwareList(Entries, available));
    public Func<SoftwareEntry, InstallResult?> Answer { get; init; } = _ => new InstallResult(InstallOutcome.Installed);

    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(available);
    public Task<InstalledSoftware> FindInstalledAsync(CancellationToken ct) => Task.FromResult(InstalledSoftware.Nothing with { WingetIds = new HashSet<string> { "Mozilla.Firefox" }, NameKeys = new HashSet<string> { SoftwareNames.Key("Epson Scan 2") } });
    public bool Internet { get; init; } = true;
    public bool HasInternet() => Internet;

    public async Task<InstallResult> InstallAsync(SoftwareEntry software, CancellationToken ct)
    {
        if (Answer(software) is { } result) return result;
        await Task.Delay(Timeout.Infinite, ct);
        return new InstallResult(InstallOutcome.Cancelled);
    }
}

internal static class Env
{
    /// <summary>Avance donnée à l'horloge, pour montrer sans attendre ce qui n'apparaît qu'après un moment.</summary>
    public static long Ahead { get; set; }

    private static long Now() => Environment.TickCount64 + Ahead;

    /// <summary>Windows ne trouve pas le dossier Images de ce PC.</summary>
    private sealed class WithoutPictures(IKnownFolders folders) : IKnownFolders
    {
        public IReadOnlyList<string> CloudFolders => folders.CloudFolders;
        public string? Find(KnownFolder folder) => folder == KnownFolder.Pictures ? null : folders.Find(folder);
        public string FindOrCreate(KnownFolder folder) => folder == KnownFolder.Pictures ? throw new DirectoryNotFoundException("Images") : folders.FindOrCreate(folder);
    }

    public static bool HidePictures { get; set; }

    public static AppEnvironment Create(string folder, string name, INetworkView network, IUi ui, IReadOnlyList<LocalDrive>? drives = null, PowerState power = default, FakeInstaller? software = null)
    {
        software ??= new FakeInstaller();
        var files = new SessionFiles(Path.Combine(folder, "travail"));
        Directory.CreateDirectory(files.Folder);
        IKnownFolders folders = new FolderSetUnder(Path.Combine(folder, "profil"));
        if (HidePictures && name == "PC-NEUF") folders = new WithoutPictures(folders);
        return new AppEnvironment
        {
            Clock = Now,
            Sleep = new SleepWatch(Now),
            PcName = name,
            Files = files,
            Network = network,
            Folders = folders,
            Locations = new SystemLocations(),
            Ui = ui,
            Dialogs = new NoDialogs(),
            Firewall = new NoFirewall(),
            Steam = new SteamInFolder(Path.Combine(folder, "Steam")),
            Wallpaper = new WallpaperInFolder(Path.Combine(folder, "profil")),
            Software = software,
            Installer = software,
            SourceDrives = () => [],
            DestinationDrives = () => drives ?? DriveList.Fixed(),
            Power = () => power,
            KeepAwake = () => new Nothing(),
            ReopenAfterRestart = _ => { },
        };
    }
}
