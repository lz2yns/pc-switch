using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using PcSwitch.Core;
using PcSwitch.Core.IO;
using PcSwitch.TestHost;

namespace PcSwitch.Tests;

/// <summary>
/// Bout en bout, dans les conditions de l'application : deux vrais programmes séparés, le vrai réseau chiffré,
/// les vrais réglages. On coupe le réseau et on tue les programmes sans prévenir.
/// </summary>
public sealed partial class TwoProcessTests(ITestOutputHelper output)
{
    private const long MemoryLimit = 500L * 1024 * 1024;

    [GeneratedRegex(@"^PROGRES (\S+) (\S+) ")]
    private static partial Regex Progress();

    /// <summary>Un des deux programmes, dont on lit la progression au fil de l'eau.</summary>
    private sealed class App : IDisposable
    {
        private readonly Process _process;
        private readonly ManualResetEventSlim _ended = new();
        private volatile string _last = "", _end = "", _code = "";
        private double _percent;

        public App(params string[] arguments)
        {
            _process = Process.Start(ProcessKillTests.TestHost(arguments))!;
            new Thread(() =>
            {
                while (_process.StandardOutput.ReadLine() is { } line)
                {
                    if (Progress().Match(line) is { Success: true } match) Volatile.Write(ref _percent, double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
                    else if (line.StartsWith("CODE ")) _code = line[5..];
                    else if (line.StartsWith("FIN ")) _end = line;
                    _last = line;
                }
                _ended.Set();
            }) { IsBackground = true }.Start();
        }

        public double Percent => Volatile.Read(ref _percent);
        public string Code => _code;
        public string End => _end;
        public string Last => _last;
        public bool HasExited => _process.HasExited;
        public int ExitCode => _process.ExitCode;

        public long PeakMemory
        {
            get
            {
                _process.Refresh();
                return _process.HasExited ? 0 : _process.PeakWorkingSet64;
            }
        }

        public void Kill()
        {
            _process.Kill();
            _process.WaitForExit();
        }

        public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds) && _ended.Wait(5000);

        public void Dispose()
        {
            if (!_process.HasExited) Kill();
            _process.Dispose();
        }
    }

    private static int FreePort()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }

    [Fact]
    public void Coupure_du_reseau_et_arrets_brutaux_puis_comparaison_de_toutes_les_empreintes()
    {
        using var area = new TestArea();
        string source = Path.Combine(area.Root, "ancien"), profile = area.Folder("nouveau"), oldWork = area.Folder("travail-ancien"), newWork = area.Folder("travail-nouveau");
        TestData.Generate(source, smallFiles: 3000, largeFileBytes: 1500L * 1024 * 1024);
        var before = FolderSnapshot.Take(source);

        int port = FreePort();
        using var cable = new Cable(port);
        App StartNew() => new("nouveau", profile, newWork, port.ToString());
        var newPc = StartNew();
        TwoPcs.Until(() => newPc.Code.Length > 0, "code affiché");
        string code = newPc.Code;
        App StartOld() => new("ancien", source, oldWork, cable.Port.ToString(), code);
        var oldPc = StartOld();
        long peakNew = 0, peakOld = 0;
        var events = new List<string>();
        var watch = Stopwatch.StartNew();
        try
        {
            void WaitFor(double percent)
            {
                TwoPcs.Until(() =>
                {
                    peakNew = Math.Max(peakNew, newPc.PeakMemory);
                    peakOld = Math.Max(peakOld, oldPc.PeakMemory);
                    Assert.False(newPc.HasExited || oldPc.HasExited, $"arrêt imprévu : {newPc.Last} / {oldPc.Last}");
                    return newPc.Percent >= percent;
                }, $"{percent} %", seconds: 90);
                events.Add($"{watch.Elapsed.TotalSeconds,5:F1} s  {newPc.Percent,5:F1} %");
            }

            WaitFor(25);
            cable.Unplugged = true;
            cable.Cut();
            Thread.Sleep(1500);
            cable.Unplugged = false;
            events[^1] += "  câble débranché 1,5 s";

            WaitFor(50);
            newPc.Kill();
            newPc.Dispose();
            events[^1] += "  nouveau PC : programme tué";
            newPc = StartNew();

            WaitFor(65);
            oldPc.Kill();
            oldPc.Dispose();
            events[^1] += "  ancien PC : programme tué";
            oldPc = StartOld();

            WaitFor(80);
            oldPc.Kill();
            newPc.Kill();
            oldPc.Dispose();
            newPc.Dispose();
            events[^1] += "  les deux programmes tués";
            newPc = StartNew();
            oldPc = StartOld();

            TwoPcs.Until(() =>
            {
                peakNew = Math.Max(peakNew, newPc.PeakMemory);
                peakOld = Math.Max(peakOld, oldPc.PeakMemory);
                return newPc.HasExited && oldPc.HasExited;
            }, "fin des deux programmes", seconds: 90);
            Assert.True(newPc.WaitForExit(5000) && oldPc.WaitForExit(5000));
            events.Add($"{watch.Elapsed.TotalSeconds,5:F1} s  {newPc.End} | ancien : {oldPc.End}");
            Assert.Equal((0, 0), (newPc.ExitCode, oldPc.ExitCode));
        }
        finally
        {
            foreach (string line in events) output.WriteLine(line);
            output.WriteLine($"mémoire maximale : nouveau {peakNew >> 20} Mo, ancien {peakOld >> 20} Mo");
            newPc.Dispose();
            oldPc.Dispose();
        }

        Assert.Empty(before.Differences(FolderSnapshot.Take(Path.Combine(profile, "Documents"))));
        Assert.Empty(before.Differences(FolderSnapshot.Take(source)));
        Assert.DoesNotContain(FolderSnapshot.Take(profile, withHashes: false).Items.Keys, p => PartialNames.IsPartial(LongPath.NameOf(p)));
        Assert.InRange(peakNew, 1, MemoryLimit);
        Assert.InRange(peakOld, 1, MemoryLimit);
        // Chacun a effacé ses fichiers de travail ; il ne reste que le journal technique.
        foreach (string work in new[] { oldWork, newWork }) Assert.All(Directory.GetFiles(work), f => Assert.StartsWith("technique.log", Path.GetFileName(f)));
    }
}
