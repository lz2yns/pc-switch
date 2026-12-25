using Microsoft.Win32.SafeHandles;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.IO;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Scan;
using PcSwitch.TestHost;

namespace PcSwitch.Tests;

/// <summary>Dossier de travail jetable.</summary>
public sealed class TestArea : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "pcs-" + Guid.NewGuid().ToString("N")[..10]);

    static TestArea()
    {
        // Pour comprendre un échec rare : journal technique de toutes les copies de la série.
        if (Environment.GetEnvironmentVariable("PCSWITCH_TEST_LOG") is { Length: > 0 } file) Log.Open(file);
    }

    public TestArea() => Directory.CreateDirectory(Root);

    public string Folder(string name)
    {
        string path = Path.Combine(Root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public static string Write(string folder, string relative, byte[] content)
    {
        string path = LongPath.Extend(LongPath.Combine(folder, relative));
        Directory.CreateDirectory(path[..path.LastIndexOf('\\')]);
        File.WriteAllBytes(path, content);
        return path;
    }

    public static string Write(string folder, string relative, string content) => Write(folder, relative, System.Text.Encoding.UTF8.GetBytes(content));

    public static byte[] Random(int seed, int size)
    {
        byte[] data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    public void Dispose()
    {
        try
        {
            Clear(LongPath.Extend(Root));
        }
        catch (IOException)
        {
            // L'antivirus peut encore tenir un fichier ; le dossier temporaire sera nettoyé par Windows.
        }
    }

    private static void Clear(string directory)
    {
        var items = new List<DirectoryItem>();
        DirectoryLister.List(directory, items);
        foreach (var item in items)
        {
            string path = directory + "\\" + item.Name;
            if (item.IsDirectory && !item.IsLink) Clear(path);
            else if (item.IsDirectory) Directory.Delete(path);
            else
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        Directory.Delete(directory);
    }
}

/// <summary>Système de fichiers de destination dont on déclenche les pannes à volonté.</summary>
public sealed class FaultyFileSystem : DestinationFileSystem
{
    private long _written;

    /// <summary>Octets acceptés avant que le disque ne soit « plein ».</summary>
    public long Capacity { get; set; } = long.MaxValue;

    /// <summary>Abîme les données au moment de l'écriture : position dans le fichier → faut-il corrompre ?</summary>
    public Func<int, long, bool>? Corrupt { get; set; }

    public Func<string, bool>? RefuseCreation { get; set; }

    /// <summary>Le disque a été débranché : Windows répond que l'appareil n'est plus là.</summary>
    public bool Unplugged { get; set; }

    /// <summary>Disque lent : attente à chaque création de fichier.</summary>
    public TimeSpan CreationDelay { get; set; }

    /// <summary>Fichiers relus après la reprise.</summary>
    public int Reads;

    public override int Read(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        Interlocked.Increment(ref Reads);
        return base.Read(handle, buffer, offset);
    }

    /// <summary>L'application « meurt » au n-ième renommage (jamais si négatif).</summary>
    public int CrashOnRename { get; set; } = -1;

    /// <summary>Total des octets écrits.</summary>
    public long Written => Interlocked.Read(ref _written);

    private int _writes, _renames;

    public override int Rename(string from, string to, bool takeBack = false)
    {
        if (CrashOnRename >= 0 && Interlocked.Increment(ref _renames) >= CrashOnRename) throw new InvalidOperationException("Arrêt brutal simulé");
        return base.Rename(from, to, takeBack);
    }

    public override SafeFileHandle CreatePartial(string path)
    {
        if (RefuseCreation?.Invoke(path) == true) throw new WindowsIoException(IoErrors.AccessDenied, "Création du fichier", path);
        if (Unplugged) throw new IOException("The device is not connected.", unchecked((int)0x8007048F));
        if (CreationDelay > TimeSpan.Zero) Thread.Sleep(CreationDelay);
        return base.CreatePartial(path);
    }

    public override void Write(SafeFileHandle handle, ReadOnlySpan<byte> data, long offset)
    {
        if (Interlocked.Add(ref _written, data.Length) > Capacity)
        {
            // Comme un vrai disque : une partie des octets passe avant l'erreur.
            base.Write(handle, data[..(data.Length / 2)], offset);
            // Exactement l'exception de .NET, et non la nôtre : c'est elle que le moteur doit reconnaître.
            throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
        }
        if (Corrupt?.Invoke(Interlocked.Increment(ref _writes), offset) == true)
        {
            byte[] damaged = data.ToArray();
            damaged[damaged.Length / 2] ^= 0x01;
            base.Write(handle, damaged, offset);
            return;
        }
        base.Write(handle, data, offset);
    }

    public override long GetFreeBytes(string path) => Capacity == long.MaxValue ? base.GetFreeBytes(path) : Math.Max(0, Capacity - Interlocked.Read(ref _written));
}

/// <summary>Un « ancien PC » et un « nouveau PC » réduits à deux dossiers, reliés par le vrai moteur.</summary>
public sealed class CopyRig : IDisposable
{
    public TestArea Area { get; } = new();
    public string Source { get; }
    public string Destination { get; }
    public FaultyFileSystem Disk { get; } = new();
    public TransferOptions Options { get; set; } = new()
    {
        BlockSize = 64 * 1024,
        RetryDelay = TimeSpan.FromMilliseconds(30),
        ReconnectDelay = TimeSpan.FromMilliseconds(20),
        FreeSpaceFloor = 0,
        CheckpointBytes = 256 * 1024,
        CheckpointInterval = TimeSpan.FromMilliseconds(100),
        MaxUnverifiedBytes = 512 * 1024,
        SmallWriters = 4,
        SmallReaders = 4,
    };

    public SourceManifest Manifest { get; private set; } = null!;
    public TransferJournal Journal { get; private set; } = null!;

    /// <summary>Appelé à chaque bloc lu sur l'ancien PC (chemin complet, position atteinte).</summary>
    public Action<string, long>? BlockRead { get; set; }

    public CopyRig()
    {
        Source = Area.Folder("ancien");
        Destination = Area.Folder("nouveau");
    }

    private string ManifestFile => Path.Combine(Area.Root, "liste.db");
    private string JournalFile => Path.Combine(Area.Root, "journal.db");

    public void Scan(ExclusionRules? rules = null)
    {
        Manifest = SourceManifest.Create(ManifestFile);
        var totals = new SourceScanner(rules ?? new ExclusionRules(new SystemLocations())).Scan(new ScanRoot { Id = 1, BasePath = Source }, Manifest);
        Manifest.SaveRoot(new SourceRoot { Id = 1, Kind = RootKind.Folder, Label = "Test", BasePath = Source, Selected = true, Totals = totals });
        Manifest.Flush();
        Journal = TransferJournal.Create(JournalFile);
        ManifestTransfer.CopyLocally(Manifest, Journal);
        Journal.SaveDestination(1, Destination);
    }

    /// <summary>Lance (ou reprend) la copie avec un moteur neuf, comme après un redémarrage de l'application.</summary>
    public EngineOutcome Run(CancellationToken ct = default) => Run(out _, ct);

    public EngineOutcome Run(out TransferSnapshot snapshot, CancellationToken ct = default)
    {
        using var engine = new ReceiverEngine(Journal, Options, Disk);
        using var server = new SourceLaneServer(Manifest, Options) { BlockRead = BlockRead };
        var outcome = engine.Run(new LocalLaneSource(server), ct);
        snapshot = engine.Snapshot();
        return outcome;
    }

    /// <summary>Ferme et rouvre les deux bases, comme après un arrêt des deux applications.</summary>
    public void ReopenDatabases()
    {
        Manifest.Dispose();
        Journal.Dispose();
        Manifest = SourceManifest.Open(ManifestFile);
        Journal = TransferJournal.Open(JournalFile);
    }

    public void AssertIdentical(bool directoryDates = true) =>
        Assert.Empty(FolderSnapshot.Take(Source).Differences(FolderSnapshot.Take(Destination), directoryDates));

    public string ReadNew(string relative) => File.ReadAllText(LongPath.Extend(LongPath.Combine(Destination, relative)));

    public bool ExistsNew(string relative) => File.Exists(LongPath.Extend(LongPath.Combine(Destination, relative)));

    public string[] AllNewFiles() => [.. FolderSnapshot.Take(Destination, withHashes: false).Items.Where(i => !i.Value.IsDirectory).Select(i => i.Key)];

    public void Dispose()
    {
        Manifest?.Dispose();
        Journal?.Dispose();
        Area.Dispose();
    }
}
