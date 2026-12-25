using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using PcSwitch.Core.IO;
using PcSwitch.TestHost;

namespace PcSwitch.Tests;

/// <summary>Lance une vraie copie dans un autre processus et le tue sans prévenir.</summary>
public partial class ProcessKillTests
{
    [GeneratedRegex(@"^PROGRES (\S+) ")]
    private static partial Regex Progress();

    internal static ProcessStartInfo TestHost(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "PcSwitch.TestHost.exe"))
        {
            RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        // Le .NET qui exécute les tests sert aussi au processus lancé.
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        return start;
    }

    [Fact]
    public void Arret_brutal_a_20_50_et_80_pour_cent_puis_reprise()
    {
        using var area = new TestArea();
        string source = Path.Combine(area.Root, "ancien"), destination = area.Folder("nouveau"), work = area.Folder("travail");
        TestData.Generate(source, smallFiles: 3000, largeFileBytes: 400L * 1024 * 1024);
        var before = FolderSnapshot.Take(source);

        var killedAt = new List<double>();
        foreach (double limit in new[] { 20.0, 50.0, 80.0 })
        {
            using var process = Process.Start(TestHost("copie-locale", source, destination, work))!;
            while (process.StandardOutput.ReadLine() is { } line)
            {
                if (Progress().Match(line) is not { Success: true } match) continue;
                double percent = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                if (percent < limit) continue;
                process.Kill();
                killedAt.Add(percent);
                break;
            }
            process.WaitForExit();
        }
        Assert.NotEmpty(killedAt);
        Assert.Contains(killedAt, p => p is >= 20 and < 100);

        using (var last = Process.Start(TestHost("copie-locale", source, destination, work))!)
        {
            string output = last.StandardOutput.ReadToEnd();
            last.WaitForExit();
            Assert.Contains("FIN Completed", output);
            Assert.Equal(0, last.ExitCode);
        }
        Assert.Empty(before.Differences(FolderSnapshot.Take(destination)));
        Assert.Empty(before.Differences(FolderSnapshot.Take(source)));
        Assert.DoesNotContain(FolderSnapshot.Take(destination, withHashes: false).Items.Keys, p => PartialNames.IsPartial(LongPath.NameOf(p)));
    }
}
