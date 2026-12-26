using PcSwitch.Core.Engine;

namespace PcSwitch.Network.Sessions;

public enum PcRole { Old = 1, New = 2 }

/// <summary>
/// Association enregistrée (chiffrée par Windows) : permet de reprendre après un redémarrage sans retaper de code.
/// </summary>
public sealed record SavedSession
{
    public required PcRole Role { get; init; }
    public required Guid SessionId { get; init; }
    public required byte[] Certificate { get; init; }
    public required byte[] PrivateKey { get; init; }
    public required byte[] PeerFingerprint { get; init; }
    public required string PeerName { get; init; }

    /// <summary>Identifiant annoncé par le nouveau PC : l'ancien le retrouve même s'il a changé d'adresse.</summary>
    public Guid NewPcId { get; init; }

    /// <summary>Dernière adresse connue du nouveau PC.</summary>
    public string? LastAddress { get; init; }
    public int LastPort { get; init; }

    public Identity Me => Identity.Restore(Certificate, PrivateKey);
}

/// <summary>Durées de la liaison. Les valeurs par défaut sont celles de l'application ; les tests les réduisent.</summary>
public sealed record SessionTimings
{
    /// <summary>Un signe de vie part au moins aussi souvent.</summary>
    public TimeSpan PingEvery { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Sans nouvelles pendant ce temps, l'ancien PC tente une deuxième liaison, sans toucher à la première :
    /// si le réseau a seulement hésité, rien n'est coupé ; s'il a vraiment changé, la relève est déjà prête.
    /// </summary>
    public TimeSpan DoubtAfter { get; init; } = TimeSpan.FromSeconds(6);

    /// <summary>
    /// Sans aucune nouvelle pendant ce temps, la liaison est considérée comme perdue. Un Wi-Fi peut rester figé une
    /// vingtaine de secondes (box qui change de canal, PC qui s'éloigne) puis repartir comme si de rien n'était.
    /// </summary>
    public TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Temps laissé au nouveau PC pour se décrire. Au-delà (disque endormi ou en panne), il se présente avec ce qu'il sait déjà.</summary>
    public TimeSpan IntroduceWithin { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Attente entre deux tentatives de reconnexion.</summary>
    public TimeSpan RetryConnect { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <summary>Quand la coupure dure, l'ancien PC interroge à cet intervalle toutes les adresses voisines, une par une.</summary>
    public TimeSpan SearchEverywhereEvery { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan StatusEvery { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Même quand plus rien ne change (pause, fin), l'état est répété de temps en temps à l'autre PC.</summary>
    public TimeSpan RepeatStatus { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan SpeedTest { get; init; } = TimeSpan.FromSeconds(2.5);

    /// <summary>Un meilleur chemin (câble branché en cours de route) doit rester visible ce temps-là avant d'être utilisé.</summary>
    public TimeSpan BetterPathAfter { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>Durée probable d'un transfert, affichée avant de commencer.</summary>
public static class DurationEstimate
{
    /// <summary>Au-delà, ce sont les disques et non le réseau qui limitent.</summary>
    private const double DiskLimit = 150_000_000;

    public static TimeSpan For(long files, long bytes, double networkBytesPerSecond)
    {
        double speed = Math.Clamp(networkBytesPerSecond, 100_000, DiskLimit);
        return TimeSpan.FromSeconds((bytes + files * (double)ProgressEstimate.FileOverhead) / speed);
    }
}
