using System.Text.Json;
using System.Text.Json.Serialization;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Extras;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Software;

namespace PcSwitch.Network.Sessions;

/// <summary>Messages échangés entre les deux applications pendant tout le transfert.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t")]
[JsonDerivedType(typeof(OldPcHello), "ancien")]
[JsonDerivedType(typeof(NewPcHello), "nouveau")]
[JsonDerivedType(typeof(SpeedTestResult), "vitesse")]
[JsonDerivedType(typeof(StartTransfer), "commencer")]
[JsonDerivedType(typeof(SendList), "liste?")]
[JsonDerivedType(typeof(ListComplete), "liste")]
[JsonDerivedType(typeof(StartProblem), "probleme")]
[JsonDerivedType(typeof(NewPcChanged), "change")]
[JsonDerivedType(typeof(Lanes), "flux")]
[JsonDerivedType(typeof(Status), "etat")]
[JsonDerivedType(typeof(Command), "ordre")]
[JsonDerivedType(typeof(Farewell), "adieu")]
public abstract record Message
{
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this, Options);

    public static Message Decode(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize<Message>(json, Options) ?? throw new JsonException("Message vide.");
}

/// <summary>Présentation de l'ancien PC, envoyée à chaque (re)connexion.</summary>
public sealed record OldPcHello(string Name, LinkKind Link, bool OnBattery) : Message
{
    /// <summary>Il a des jeux Steam à copier : le nouveau PC proposera d'installer Steam s'il ne l'a pas.</summary>
    public bool HasSteamGames { get; init; }
}

/// <summary>
/// Présentation du nouveau PC, envoyée à chaque (re)connexion. Sans elle, l'ancien PC ne peut rien commencer : elle part
/// toujours, même incomplète (listes vides), et <see cref="NewPcChanged"/> la complète ensuite.
/// </summary>
public sealed record NewPcHello(string Name, LinkKind Link, long LinkSpeed, bool OnBattery, Guid InstanceId, IReadOnlyList<DriveSpace> Drives,
    IReadOnlyList<PlannedPlace> Places, TransferPhase Phase) : Message
{
    /// <summary>Null tant qu'on ne sait pas.</summary>
    public SteamState? Steam { get; init; }
}

/// <summary>Steam sur le nouveau PC.</summary>
/// <param name="Games">Numéros des jeux déjà installés.</param>
public sealed record SteamState(bool IsInstalled, bool IsRunning, IReadOnlyList<int> Games);

/// <summary>Un disque du nouveau PC.</summary>
public sealed record DriveSpace(string Root, string Label, long Free, long Total);

/// <summary>Où ira une catégorie si on ne choisit pas d'autre disque.</summary>
public sealed record PlannedPlace(RootKind Kind, string DriveRoot, bool KeptOutOfCloud)
{
    /// <summary>Windows ne trouve pas ce dossier sur le nouveau PC : les fichiers iront dans « Ancien PC ».</summary>
    public bool FolderMissing { get; init; }
}

/// <summary>Vitesse mesurée par le nouveau PC pendant l'essai lancé par l'ancien.</summary>
public sealed record SpeedTestResult(double BytesPerSecond) : Message;

/// <summary>Un ensemble coché. <paramref name="OtherDrive"/> : disque choisi à la place de l'emplacement normal.</summary>
public sealed record ChosenRoot(int Id, RootKind Kind, string Label, string OriginalPath, long Files, long Bytes, string? OtherDrive);

public sealed record StartTransfer(IReadOnlyList<ChosenRoot> Roots, IReadOnlyList<NotChosenItem>? NotChosen = null) : Message
{
    /// <summary>Logiciels de l'ancien PC, si leur liste est cochée.</summary>
    public IReadOnlyList<SoftwareEntry>? Software { get; init; }

    /// <summary>Façon d'afficher le fond d'écran, s'il est coché.</summary>
    public WallpaperStyle? Wallpaper { get; init; }
}

/// <summary>Pendant que l'utilisateur choisit, un disque du nouveau PC a été branché, retiré ou rempli, ou Steam y a été installé, ouvert ou fermé.</summary>
public sealed record NewPcChanged(IReadOnlyList<DriveSpace> Drives, IReadOnlyList<PlannedPlace> Places, SteamState? Steam) : Message;

/// <summary>Le nouveau PC est prêt à recevoir la liste, à partir de ces positions (0 au début, plus loin après une coupure).</summary>
public sealed record SendList(long AfterDirectory, long AfterSkipped, long AfterFile) : Message;

public sealed record ListComplete(long Directories, long Skipped, long Files, long Bytes) : Message;

public enum StartProblemKind { NotEnoughSpace, CannotWrite, UnknownDrive, SteamOpen }

public sealed record StartProblem(StartProblemKind Kind, string Detail) : Message;

/// <summary>Nombre de flux de données que l'ancien PC doit tenir ouverts.</summary>
public sealed record Lanes(int Count) : Message;

/// <summary>Où en est le transfert, vu du nouveau PC.</summary>
public enum TransferPhase
{
    WaitingForChoice = 0,
    ReceivingList = 1,

    /// <summary>Contrôle de ce qui avait été copié avant une interruption.</summary>
    Checking = 2,
    Copying = 3,
    Paused = 4,
    DiskFull = 5,
    DestinationLost = 6,
    Finished = 7,

    /// <summary>Pause demandée : ce qui est déjà reçu finit d'être écrit et vérifié.</summary>
    Pausing = 8,
}

public sealed record Status(TransferPhase Phase, TransferSnapshot Progress) : Message;

public enum CommandKind { Pause, Resume, RetryErrors }

public sealed record Command(CommandKind Kind) : Message;

/// <summary>Le transfert est terminé ou abandonné : les deux PC effacent l'association.</summary>
public sealed record Farewell(bool Completed) : Message;
