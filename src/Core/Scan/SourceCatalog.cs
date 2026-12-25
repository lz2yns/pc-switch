using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PcSwitch.Core.IO;
using PcSwitch.Core.Plan;
using PcSwitch.Core.Steam;

namespace PcSwitch.Core.Scan;

/// <summary>Rubrique sous laquelle un élément est présenté.</summary>
public enum SourceGroup { Personal, Elsewhere, Games, Settings }

/// <summary>Remarque utile à l'utilisateur au moment de cocher.</summary>
public enum SourceHint
{
    None,

    /// <summary>Contenu aussi présent dans OneDrive : il reviendra en s'y connectant.</summary>
    AlsoInCloud,

    /// <summary>Disque externe : on peut aussi le brancher directement sur le nouveau PC.</summary>
    ExternalDisk,

    /// <summary>Contient des programmes : à réinstaller plutôt qu'à copier.</summary>
    LooksLikeProgram,

    /// <summary>Ajouté par l'utilisateur.</summary>
    AddedByHand,
}

/// <summary>Un élément de l'ancien PC que l'utilisateur peut cocher.</summary>
public sealed record SourceProposal
{
    public required int Id { get; init; }
    public required RootKind Kind { get; init; }
    public required SourceGroup Group { get; init; }
    public required string Label { get; init; }
    public required string Path { get; init; }
    public IReadOnlyList<string>? Include { get; init; }
    public bool CheckedByDefault { get; init; }
    public SourceHint Hint { get; init; }

    /// <summary>Proposé seulement s'il contient quelque chose.</summary>
    public bool HideWhenEmpty { get; init; }

    /// <summary>Jeu Steam : ses numéros, pour savoir s'il est déjà sur le nouveau PC.</summary>
    public IReadOnlyList<int> SteamApps { get; init; } = [];

    /// <summary>Texte plus parlant que la taille et le nombre de fichiers (« 84 logiciels »).</summary>
    public string? Summary { get; init; }

    /// <summary>Ce qui n'a pas pu être préparé, à signaler dans le rapport.</summary>
    public IReadOnlyList<UnreadablePart> Unreadable { get; init; } = [];

    /// <summary>Emplacements réservés par cet élément : aucun autre ne les copiera.</summary>
    public IEnumerable<string> Places => Include is null ? [Path] : Include.Select(part => LongPath.Combine(Path, part));
}

public sealed record UnreadablePart(string Name, Reason Reason);

/// <summary>
/// Repère ce que l'ancien PC peut transférer : dossiers personnels (demandés à Windows), autres disques, et dossiers rangés
/// ailleurs qu'on oublierait facilement. Dans le doute, un élément est coché : mieux vaut copier trop que perdre.
/// </summary>
public sealed class SourceCatalog(IKnownFolders folders, ExclusionRules rules, Func<IReadOnlyList<LocalDrive>> drives)
{
    private static readonly (KnownFolder Folder, RootKind Kind, string Label)[] Personal =
    [
        (KnownFolder.Desktop, RootKind.Desktop, "Bureau"),
        (KnownFolder.Documents, RootKind.Documents, "Documents"),
        (KnownFolder.Pictures, RootKind.Pictures, "Images"),
        (KnownFolder.Videos, RootKind.Videos, "Vidéos"),
        (KnownFolder.Music, RootKind.Music, "Musique"),
        (KnownFolder.Downloads, RootKind.Downloads, "Téléchargements"),
    ];

    /// <summary>Dossiers créés à la racine du disque par du matériel ou des programmes, jamais par l'utilisateur.</summary>
    private static readonly HashSet<string> NotPersonalAtRoot = new(StringComparer.OrdinalIgnoreCase)
    {
        "Users", "Utilisateurs", "Documents and Settings", "Intel", "AMD", "NVIDIA", "Drivers", "inetpub", "XboxGames", "Riot Games", "ESD", "eSupport", "SWSetup", "hp", "Dell", "OEM",
    };

    /// <summary>Disque de Windows, dont la racine est examinée. Null pour s'en tenir au dossier personnel (essais).</summary>
    public string? SystemDrive { get; init; }

    /// <summary>Steam sur ce PC, dont chaque jeu est proposé. Null pour ne pas s'en occuper.</summary>
    public SteamInstallation? Steam { get; init; }

    /// <summary>Indique si un disque est branché en USB.</summary>
    public Func<string, bool> IsExternal { get; init; } = UsbDisks.IsUsb;

    private int _lastId;
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<SourceProposal> Find()
    {
        var found = new List<SourceProposal>();
        foreach (var (folder, kind, label) in Personal)
            if (folders.Find(folder) is { } path)
                Add(found, new SourceProposal { Id = 0, Kind = kind, Group = SourceGroup.Personal, Label = label, Path = path, CheckedByDefault = true });

        if (folders.Find(KnownFolder.SavedGames) is { } games)
            Add(found, new SourceProposal { Id = 0, Kind = RootKind.SavedGames, Group = SourceGroup.Games, Label = "Parties enregistrées", Path = games, CheckedByDefault = true });
        if (Steam is not null) AddSteam(found, Steam);

        if (folders.Find(KnownFolder.Profile) is { } profile) AddFoldersIn(found, profile, fromProfile: true);
        if (SystemDrive is not null) AddFoldersIn(found, LongPath.Normalize(SystemDrive), fromProfile: false);

        foreach (var drive in drives())
        {
            if (SystemDrive is not null && drive.Root.Equals(LongPath.Normalize(SystemDrive), StringComparison.OrdinalIgnoreCase)) continue;
            bool external = IsExternal(drive.Root);
            Add(found, new SourceProposal
            {
                Id = 0,
                Kind = RootKind.Disk,
                Group = SourceGroup.Elsewhere,
                Label = $"Disque {drive.Root[..2]}" + (string.IsNullOrWhiteSpace(drive.Label) ? "" : $" ({drive.Label.Trim()})"),
                Path = drive.Root,
                CheckedByDefault = !external,
                Hint = external ? SourceHint.ExternalDisk : SourceHint.None,
            });
        }
        return found;
    }

    /// <summary>Dossier désigné par l'utilisateur. Rend la raison d'un refus, ou l'élément à ajouter.</summary>
    public (SourceProposal? Proposal, Reason Refusal) Choose(string folder)
    {
        string path = LongPath.Normalize(folder);
        if (rules.CheckChosenFolder(path) is var refusal and not Reason.None) return (null, refusal);
        var found = new List<SourceProposal>();
        Add(found, new SourceProposal
        {
            Id = 0,
            Kind = LongPath.IsVolumeRoot(path) ? RootKind.Disk : RootKind.Folder,
            Group = SourceGroup.Elsewhere,
            Label = LongPath.IsVolumeRoot(path) ? $"Disque {path[..2]}" : LongPath.NameOf(path),
            Path = path,
            CheckedByDefault = true,
            Hint = SourceHint.AddedByHand,
        });
        return found.Count == 1 ? (found[0], Reason.None) : (null, Reason.CoveredElsewhere);
    }

    /// <summary>Ajoute un élément préparé par PC Switch lui-même (favoris, fond d'écran, liste des logiciels).</summary>
    public SourceProposal Adopt(SourceProposal proposal)
    {
        var found = new List<SourceProposal>();
        Add(found, proposal);
        return found.Count == 1 ? found[0] : throw new InvalidOperationException("Déjà proposé : " + proposal.Label);
    }

    public void Remove(SourceProposal proposal) => _known.ExceptWith(proposal.Places);

    private void Add(List<SourceProposal> found, SourceProposal proposal)
    {
        // Deux dossiers personnels peuvent désigner le même endroit : il n'est proposé qu'une fois.
        string path = LongPath.Normalize(proposal.Path);
        if (proposal.Include is null)
        {
            if (!_known.Add(path)) return;
        }
        else
        {
            string[] parts = [.. proposal.Include.Where(part => _known.Add(LongPath.Combine(path, part)))];
            if (parts.Length == 0) return;
            proposal = proposal with { Include = parts };
        }
        found.Add(proposal with { Id = ++_lastId, Path = path });
    }

    /// <summary>Un élément par jeu installé, puis ce que Steam garde pour l'utilisateur.</summary>
    private void AddSteam(List<SourceProposal> found, SteamInstallation steam)
    {
        foreach (var game in SteamFiles.ReadGames(steam))
        {
            Add(found, new SourceProposal
            {
                Id = 0,
                Kind = RootKind.SteamGame,
                Group = SourceGroup.Games,
                Label = game.Name,
                Path = game.Library,
                Include = game.Parts,
                SteamApps = game.AppIds,
                CheckedByDefault = true,
            });
        }
        if (steam.UserData is { } data)
            Add(found, new SourceProposal { Id = 0, Kind = RootKind.SteamData, Group = SourceGroup.Games, Label = "Captures et sauvegardes Steam", Path = data, CheckedByDefault = true, HideWhenEmpty = true });
    }

    private void AddFoldersIn(List<SourceProposal> found, string parent, bool fromProfile)
    {
        var items = new List<DirectoryItem>();
        if (DirectoryLister.List(parent, items) is not 0) return;
        const uint hiddenOrSystem = 0x2 | 0x4;
        var looseFiles = new List<string>();
        foreach (var item in items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (item.IsLink || (item.Attributes & hiddenOrSystem) != 0 || item.Name.StartsWith('.')) continue;
            string path = LongPath.Combine(parent, item.Name);
            if (!item.IsDirectory)
            {
                if (fromProfile && rules.CheckFile(path, item.Name) == Reason.None) looseFiles.Add(item.Name);
                continue;
            }
            if (rules.CheckDirectory(path, item.Name) != Reason.None || (!fromProfile && NotPersonalAtRoot.Contains(item.Name))) continue;
            // Un dossier qui ne fait que contenir des dossiers déjà proposés n'apporte rien, mais il sera vide et donc masqué.
            bool cloud = folders.IsInCloud(path);
            bool program = !cloud && ContainsPrograms(path);
            Add(found, new SourceProposal
            {
                Id = 0,
                Kind = RootKind.Folder,
                Group = SourceGroup.Elsewhere,
                Label = item.Name,
                Path = path,
                CheckedByDefault = !cloud && !program,
                Hint = cloud ? SourceHint.AlsoInCloud : program ? SourceHint.LooksLikeProgram : SourceHint.None,
                HideWhenEmpty = true,
            });
        }
        if (looseFiles.Count > 0)
        {
            Add(found, new SourceProposal
            {
                Id = 0,
                Kind = RootKind.Folder,
                Group = SourceGroup.Elsewhere,
                Label = "Fichiers isolés de votre dossier personnel",
                Path = parent,
                Include = looseFiles,
                CheckedByDefault = true,
                HideWhenEmpty = true,
            });
        }
    }

    /// <summary>Un programme se reconnaît à ses fichiers .exe et .dll, présents dès les deux premiers niveaux.</summary>
    private static bool ContainsPrograms(string folder)
    {
        var items = new List<DirectoryItem>();
        if (DirectoryLister.List(folder, items) != 0) return false;
        if (items.Exists(IsLibrary)) return true;
        foreach (var child in items.Where(i => i.IsDirectory && !i.IsLink).Take(40).ToList())
        {
            var inside = new List<DirectoryItem>();
            if (DirectoryLister.List(LongPath.Combine(folder, child.Name), inside) == 0 && inside.Exists(IsLibrary)) return true;
        }
        return false;

        // Un .exe seul peut être un simple téléchargement ; une .dll n'existe qu'avec un programme.
        static bool IsLibrary(DirectoryItem item) => !item.IsDirectory && item.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Reconnaît les disques branchés en USB (sans droits particuliers).</summary>
public static class UsbDisks
{
    private const uint QueryProperty = 0x2D1400;
    private const int BusTypeOffset = 28, BusTypeUsb = 7, DescriptorSize = 64;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);

    public static bool IsUsb(string root)
    {
        if (root is not [var letter, ':', ..] || !char.IsAsciiLetter(letter)) return false;
        // Aucun droit de lecture ni d'écriture demandé : on ne fait que poser une question au pilote.
        using var device = CreateFileW($@"\\.\{letter}:", 0, 3, 0, 3, 0, 0);
        if (device.IsInvalid) return false;
        byte[] answer = new byte[DescriptorSize];
        return DeviceIoControl(device, QueryProperty, new byte[12], 12, answer, answer.Length, out int size, 0)
               && size > BusTypeOffset && BitConverter.ToInt32(answer, BusTypeOffset) == BusTypeUsb;
    }
}
