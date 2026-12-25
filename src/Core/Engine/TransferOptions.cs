using PcSwitch.Core.Platform;

namespace PcSwitch.Core.Engine;

/// <summary>Réglages du moteur. Les valeurs par défaut sont celles de l'application ; les tests les réduisent.</summary>
public sealed record TransferOptions
{
    /// <summary>Taille d'un bloc lu, envoyé et validé.</summary>
    public int BlockSize { get; init; } = 4 * 1024 * 1024;

    public int MinLanes { get; init; } = 2;
    public int MaxLanes { get; init; } = 4;

    /// <summary>Demandes en avance par flux : l'ancien PC a toujours du travail d'avance, sans attente par fichier.</summary>
    public int WindowFiles { get; init; } = 512;
    public long WindowBytes { get; init; } = 48L * 1024 * 1024;

    /// <summary>Petits fichiers reçus en attente d'écriture (borne la mémoire).</summary>
    public long SmallQueueBytes { get; init; } = 48L * 1024 * 1024;
    public int SmallWriters { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    /// <summary>Petits fichiers lus en même temps sur l'ancien PC, tous flux confondus.</summary>
    public int SmallReaders { get; init; } = Math.Clamp(Environment.ProcessorCount * 2, 6, 16);

    /// <summary>Fréquence des points de reprise d'un gros fichier.</summary>
    public long CheckpointBytes { get; init; } = 64L * 1024 * 1024;
    public TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Retard maximal de la relecture sur l'écriture d'un gros fichier.</summary>
    public long MaxUnverifiedBytes { get; init; } = 128L * 1024 * 1024;

    public int MaxAttempts { get; init; } = 3;

    /// <summary>Attente avant un nouvel essai (multipliée par le numéro de l'essai).</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Pause avant de rouvrir un flux qui vient de casser.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>On s'arrête avant de remplir complètement le disque : Windows a besoin d'un peu de place.</summary>
    public long FreeSpaceFloor { get; init; } = 512L * 1024 * 1024;

    /// <summary>Après une coupure de courant, les petits fichiers terminés dans cet intervalle sont relus et revérifiés.</summary>
    public TimeSpan RecheckWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Démarrage actuel de Windows : s'il a changé pendant la copie, il y a peut-être eu une coupure de courant.</summary>
    public Func<string> ThisWindowsRun { get; init; } = WindowsRun.Current;

    public TimeSpan Heartbeat { get; init; } = TimeSpan.FromSeconds(2);
}
