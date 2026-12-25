using System.Diagnostics;
using System.Globalization;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.Journal;
using PcSwitch.Core.Scan;
using PcSwitch.TestHost;

// Programme de test : il sert à lancer une copie dans un vrai processus séparé, que l'on peut tuer sans ménagement.
Console.OutputEncoding = System.Text.Encoding.UTF8;
ThreadPool.SetMinThreads(32, 32);
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

switch (args.FirstOrDefault())
{
    case "generer":
    {
        var watch = Stopwatch.StartNew();
        var made = TestData.Generate(args[1], int.Parse(args[2]), (long)(double.Parse(args[3], CultureInfo.InvariantCulture) * 1024 * 1024 * 1024));
        Console.WriteLine($"{made.Files} fichiers, {made.Bytes / 1048576.0:F1} Mo en {watch.Elapsed.TotalSeconds:F1} s");
        return 0;
    }
    case "comparer":
    {
        var watch = Stopwatch.StartNew();
        var a = FolderSnapshot.Take(args[1]);
        var b = FolderSnapshot.Take(args[2]);
        var differences = a.Differences(b);
        foreach (string line in differences) Console.WriteLine("DIFFERENCE " + line);
        Console.WriteLine($"{a.Items.Count} éléments comparés, {differences.Count} différence(s), {watch.Elapsed.TotalSeconds:F1} s");
        return differences.Count == 0 ? 0 : 1;
    }
    case "banc":
        Bench.Run(Path.GetFullPath(args[1]), int.Parse(args[2]));
        return 0;
    case "copie-locale":
        return LocalCopy.Run(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]));
    case "nouveau":
        return TwoPcsCommands.New(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), int.Parse(args[3]));
    case "ancien":
        return TwoPcsCommands.Old(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), int.Parse(args[3]), args[4]);
    default:
        Console.Error.WriteLine("Commandes : generer, comparer, copie-locale, nouveau, ancien");
        return 64;
}

internal static class LocalCopy
{
    /// <summary>Copie locale complète, ou reprise si le journal existe déjà.</summary>
    public static int Run(string source, string destination, string work)
    {
        string manifestFile = Path.Combine(work, "liste.db"), journalFile = Path.Combine(work, "journal.db");
        Log.Open(Path.Combine(work, "technique.log"));
        bool resume = File.Exists(journalFile);
        using var manifest = resume ? SourceManifest.Open(manifestFile) : SourceManifest.Create(manifestFile);
        if (!resume)
        {
            var scanner = new SourceScanner(new ExclusionRules(new SystemLocations()));
            var totals = scanner.Scan(new ScanRoot { Id = 1, BasePath = source }, manifest);
            manifest.SaveRoot(new SourceRoot { Id = 1, Kind = RootKind.Folder, Label = "Test", BasePath = source, Selected = true, Totals = totals });
            manifest.Flush();
        }
        using var journal = resume ? TransferJournal.Open(journalFile) : TransferJournal.Create(journalFile);
        if (!resume)
        {
            ManifestTransfer.CopyLocally(manifest, journal);
            journal.SaveDestination(1, destination);
        }

        var options = new TransferOptions();
        using var engine = new ReceiverEngine(journal, options);
        using var server = new SourceLaneServer(manifest, options);
        var watch = Stopwatch.StartNew();
        using var done = new ManualResetEventSlim();
        var display = new Thread(() =>
        {
            while (!done.Wait(200))
            {
                var s = engine.Snapshot();
                Console.WriteLine($"PROGRES {s.Fraction * 100:F1} {s.DoneFiles}/{s.Files} {s.BytesPerSecond / 1048576:F0}Mo/s flux={s.Lanes} reste={s.SecondsLeft:F0}s");
            }
        }) { IsBackground = true };
        display.Start();
        var outcome = engine.Run(new LocalLaneSource(server), CancellationToken.None);
        done.Set();
        display.Join();
        var t = journal.ReadTotals();
        Console.WriteLine($"FIN {outcome} copies={t.CopiedFiles} identiques={t.IdenticalFiles} erreurs={t.FailedFiles} "
                          + $"secondes={watch.Elapsed.TotalSeconds:F1} memoire_max_Mo={Process.GetCurrentProcess().PeakWorkingSet64 / 1048576}");
        foreach (var failure in journal.ReadFailures().Take(10)) Console.WriteLine($"ERREUR {failure.Reason} {failure.Detail} : {failure.Path[..Math.Min(80, failure.Path.Length)]}");
        return outcome == EngineOutcome.Completed && t.FailedFiles == 0 ? 0 : 2;
    }
}

internal static unsafe partial class Bench
{
    /// <summary>Coût des opérations de base sur ce PC (antivirus compris) : renommer par chemin, ou par le fichier déjà ouvert.</summary>
    public static void Run(string directory, int files)
    {
        byte[] content = new byte[4096];
        new Random(5).NextBytes(content);
        int run = 0;
        foreach (int threads in new[] { 4, 8 })
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = threads };
            for (int pass = 0; pass < 2; pass++)
            {
                string folder = Path.Combine(directory, "p" + ++run);
                Directory.CreateDirectory(folder);
                double byPath = Time(() => Parallel.For(0, files, options, i =>
                {
                    using (var h = Create($@"{folder}\{i}.partial")) Write(h, i);
                    File.Move($@"{folder}\{i}.partial", $@"{folder}\{i}.txt");
                }));
                folder = Path.Combine(directory, "h" + run);
                Directory.CreateDirectory(folder);
                double byHandle = Time(() => Parallel.For(0, files, options, i =>
                {
                    using var h = Create($@"{folder}\{i}.partial");
                    Write(h, i + 5_000_000);
                    RenameByHandle(h, $@"{folder}\{i}.txt");
                }));
                Console.WriteLine($"{threads} fils : par chemin {files / byPath,6:F0}/s   par descripteur {files / byHandle,6:F0}/s");
            }
        }

        void Write(Microsoft.Win32.SafeHandles.SafeFileHandle h, int i)
        {
            byte[] mine = (byte[])content.Clone();
            BitConverter.TryWriteBytes(mine, i + run * 1_000_000);
            RandomAccess.Write(h, mine, 0);
        }

        static double Time(Action work)
        {
            var watch = Stopwatch.StartNew();
            work();
            return watch.Elapsed.TotalSeconds;
        }
    }

    private static Microsoft.Win32.SafeHandles.SafeFileHandle Create(string path)
    {
        var h = CreateFile(path, 0xC0010000, 1, 0, 2, 0, 0);
        if (h.IsInvalid) throw new System.ComponentModel.Win32Exception();
        return h;
    }

    private static void RenameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, string target)
    {
        byte[] info = new byte[20 + target.Length * 2 + 2];
        BitConverter.TryWriteBytes(info.AsSpan(16), target.Length * 2);
        System.Text.Encoding.Unicode.GetBytes(target, info.AsSpan(20));
        fixed (byte* p = info)
            if (!SetFileInformationByHandle(h, 3, p, (uint)info.Length)) throw new System.ComponentModel.Win32Exception();
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    private static partial Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, byte* info, uint size);
}
