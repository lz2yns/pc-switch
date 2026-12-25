namespace PcSwitch.Core.Software;

/// <summary>
/// Les logiciels de ce PC. Sur l'ancien : la liste de ce qui est à réinstaller. Sur le nouveau : l'installation.
/// Aucun programme n'est copié, il casserait (registre, services, licences).
/// </summary>
/// <param name="workFolder">Dossier de travail de PC Switch.</param>
public sealed class PcSoftware(string workFolder, WingetClient winget) : ISoftwareLister, ISoftwareInstaller
{
    public Func<IReadOnlyList<UninstallEntry>> Programs { get; init; } = InstalledPrograms.Read;
    public Func<IReadOnlyList<StoreApp>> Apps { get; init; } = StoreApps.Read;
    public Func<bool> IsOnline { get; init; } = Internet.IsConnected;

    /// <summary>Attente maximale de winget, tout compris. Au-delà, la liste est dressée sans lui.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(100);

    private string WorkFile => Path.Combine(workFolder, "winget.json");

    public static PcSoftware OfThisPc(string workFolder) => new(workFolder, new WingetClient(WingetClient.FindProgram, new ProcessRunner()));

    public async Task<SoftwareList> ListAsync(CancellationToken ct)
    {
        var programs = Task.Run(Programs, ct);
        var apps = Task.Run(Apps, ct);
        IReadOnlyList<WingetPackage>? packages = null;
        var names = Enumerable.Empty<string>().ToLookup(n => n);
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(Patience);
            try
            {
                packages = await winget.ExportAsync(WorkFile, limit.Token).ConfigureAwait(false);
                if (packages is not null) names = await winget.ReadNamesAsync(packages, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Log.Write("winget trop lent : la liste est dressée avec ce qui a été obtenu.");
            }
        }
        return Combine(packages, names, await programs.ConfigureAwait(false), await apps.ConfigureAwait(false));
    }

    /// <summary>Réunit ce que winget sait réinstaller et le reste, à réinstaller à la main. Chaque logiciel n'apparaît qu'une fois.</summary>
    /// <param name="packages">Null si winget n'a pas répondu : tout est alors à la main.</param>
    public static SoftwareList Combine(IReadOnlyList<WingetPackage>? packages, ILookup<string, string> names, IReadOnlyList<UninstallEntry> programs, IReadOnlyList<StoreApp> apps)
    {
        var entries = new List<SoftwareEntry>();
        // Tout ce que winget reconnaît, composants compris, pour ne pas le redonner dans la liste à la main.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var publishers = programs.Where(p => !string.IsNullOrWhiteSpace(p.Name)).ToLookup(p => p.Name!.Trim(), p => p.Publisher, StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages ?? [])
        {
            var shown = names[package.Id].ToList();
            known.UnionWith(shown);
            if (WingetComponents.Contains(package.Id)) continue;
            string name = shown.OrderBy(n => n.Length).FirstOrDefault() ?? SoftwareNames.FromWingetId(package.Id);
            entries.Add(new SoftwareEntry(name, publishers[name].FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)), package.Version, package.Id));
        }

        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var program in InstalledPrograms.Recognizable(programs))
        {
            string name = program.Name!.Trim();
            if (!known.Contains(name) && listed.Add(SoftwareNames.Key(name))) entries.Add(new SoftwareEntry(name, program.Publisher, program.Version, null));
        }
        foreach (var app in apps.DistinctBy(a => a.Family, StringComparer.OrdinalIgnoreCase))
        {
            if (StoreApps.IsBuiltIn(app.Family) || known.Contains(app.Name) || !listed.Add(SoftwareNames.Key(app.Name))) continue;
            entries.Add(new SoftwareEntry(app.Name, null, null, null) { StoreFamily = StoreApps.HasStorePage(app.Family) ? app.Family : null });
        }
        return new SoftwareList(entries, packages is not null);
    }

    public Task<bool> IsAvailableAsync(CancellationToken ct) => winget.IsAvailableAsync(ct);

    public async Task<InstalledSoftware> FindInstalledAsync(CancellationToken ct)
    {
        var programs = Task.Run(Programs, ct);
        var apps = Task.Run(Apps, ct);
        var packages = await winget.ExportAsync(WorkFile, ct).ConfigureAwait(false) ?? [];
        var installed = await apps.ConfigureAwait(false);
        return new InstalledSoftware(
            packages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
            (await programs.ConfigureAwait(false)).Select(p => p.Name).Concat(installed.Select(a => a.Name)).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => SoftwareNames.Key(n!)).ToHashSet(StringComparer.Ordinal),
            installed.Select(a => a.Family).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    public bool HasInternet() => IsOnline();

    public Task<InstallResult> InstallAsync(SoftwareEntry software, CancellationToken ct) =>
        software.WingetId is { } id ? winget.InstallAsync(id, ct) : Task.FromResult(new InstallResult(InstallOutcome.NotFound));
}
