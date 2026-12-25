using PcSwitch.Core.IO;
using PcSwitch.Core.Scan;
using PcSwitch.Core.Software;

namespace PcSwitch.Core.Extras;

/// <summary>Un élément préparé, prêt à être analysé et copié comme les autres.</summary>
public sealed record PreparedExtra(SourceProposal Proposal)
{
    public IReadOnlyList<SoftwareEntry>? Software { get; init; }
    public WallpaperStyle? Wallpaper { get; init; }

    /// <summary>Un navigateur ouvert retient ses favoris : un nouvel essai a des chances de réussir.</summary>
    public bool IsWorthRetrying => Proposal.Unreadable.Any(u => u.Reason == Reason.Locked);
}

/// <summary>
/// Prépare ce qui n'est pas un simple dossier de l'utilisateur : favoris, fond d'écran et liste des logiciels.
/// Chacun devient un petit dossier de fichiers dans l'espace de travail de PC Switch ; les originaux sont seulement lus.
/// </summary>
public sealed class ExtrasBuilder(string folder, IKnownFolders folders, IWallpaper wallpaper, ISoftwareLister software)
{
    /// <summary>Ce qui sera préparé, annoncé tout de suite à l'écran.</summary>
    public IReadOnlyList<SourceProposal> Announce() =>
    [
        New(RootKind.Bookmarks, "Favoris des navigateurs", "Favoris"),
        New(RootKind.Wallpaper, "Fond d'écran", "Fond"),
        New(RootKind.Software, "Liste des logiciels à réinstaller", "Logiciels"),
    ];

    private SourceProposal New(RootKind kind, string label, string name) => new()
    {
        Id = 0,
        Kind = kind,
        Group = SourceGroup.Settings,
        Label = label,
        Path = Path.Combine(folder, name),
        CheckedByDefault = true,
        HideWhenEmpty = true,
    };

    /// <summary>Prépare un des éléments annoncés. Rend null s'il n'y a rien à copier (aucun favori, fond de couleur unie…).</summary>
    public async Task<PreparedExtra?> PrepareAsync(SourceProposal proposal, CancellationToken ct)
    {
        try
        {
            return proposal.Kind switch
            {
                RootKind.Bookmarks => PrepareBookmarks(proposal, ct),
                RootKind.Wallpaper => PrepareWallpaper(proposal),
                RootKind.Software => await PrepareSoftwareAsync(proposal, ct).ConfigureAwait(false),
                _ => null,
            };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Quoi qu'il arrive : annoncé à l'écran et dans le rapport plutôt qu'oublié.
            Log.Write("Préparation : " + proposal.Label, e);
            Directory.CreateDirectory(proposal.Path);
            return new PreparedExtra(proposal with { Unreadable = [new UnreadablePart(proposal.Label, Reason.ReadError)] });
        }
    }

    private PreparedExtra? PrepareBookmarks(SourceProposal proposal, CancellationToken ct)
    {
        var export = Bookmarks.Export(Bookmarks.FindProfiles(folders), proposal.Path, proposal.Path + ".lecture", ct);
        if (export.Count == 0 && export.Unreadable.Count == 0) return null;
        return new PreparedExtra(proposal with { Summary = Fr.Count(export.Count, "favori", "favoris"), Unreadable = export.Unreadable });
    }

    private PreparedExtra? PrepareWallpaper(SourceProposal proposal) =>
        wallpaper.Read() is { } current && WallpaperFile.Save(current.File, proposal.Path) ? new PreparedExtra(proposal with { Summary = "1 image" }) { Wallpaper = current.Style } : null;

    private async Task<PreparedExtra?> PrepareSoftwareAsync(SourceProposal proposal, CancellationToken ct)
    {
        var list = await software.ListAsync(ct).ConfigureAwait(false);
        if (list.Entries.Count == 0) return null;
        if (Directory.Exists(proposal.Path)) Directory.Delete(proposal.Path, recursive: true);
        Directory.CreateDirectory(proposal.Path);
        SoftwareListFile.Write(Path.Combine(proposal.Path, "Logiciels de l'ancien PC.html"), list, DateTime.Now);
        return new PreparedExtra(proposal with { Summary = Fr.Count(list.Entries.Count, "logiciel", "logiciels") }) { Software = list.Entries };
    }
}
