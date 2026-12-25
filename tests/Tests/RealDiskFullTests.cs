using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PcSwitch.Core;
using PcSwitch.Core.Engine;
using PcSwitch.Core.IO;
using PcSwitch.TestHost;

namespace PcSwitch.Tests;

/// <summary>Disque plein annoncé par Windows lui-même, et non simulé.</summary>
public class RealDiskFullTests
{
    private const uint SetSparse = 0x900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);

    /// <summary>Fichier « creux » : immense en apparence, il n'occupe presque rien sur le disque.</summary>
    private static void CreateHollowFile(string path, long size)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        Assert.True(DeviceIoControl(file.SafeFileHandle, SetSparse, 0, 0, 0, 0, out _, 0), "fichier creux impossible sur ce disque");
        file.SetLength(size);
    }

    [Fact]
    public void Un_fichier_plus_gros_que_la_place_libre_arrete_tout_proprement()
    {
        using var rig = new CopyRig();
        TestData.Generate(rig.Source, smallFiles: 60, largeFileBytes: 20L * 1024 * 1024);
        long free = DiskSpace.FreeBytes(rig.Destination);
        string huge = Path.Combine(rig.Source, "énorme.bin");
        CreateHollowFile(huge, free + 20L * 1024 * 1024 * 1024);
        rig.Scan();

        Assert.Equal(EngineOutcome.DiskFull, rig.Run());
        Assert.False(rig.ExistsNew("énorme.bin"));
        // La place n'a pas été grignotée par le fichier impossible à copier.
        Assert.InRange(free - DiskSpace.FreeBytes(rig.Destination), long.MinValue, 2L * 1024 * 1024 * 1024);
        // Tout fichier portant son nom définitif est complet et exact.
        var source = FolderSnapshot.Take(rig.Source, withHashes: false);
        foreach (string name in rig.AllNewFiles().Where(n => !PartialNames.IsPartial(LongPath.NameOf(n))))
            Assert.Equal(FolderSnapshot.HashFile(LongPath.Combine(rig.Source, name)), FolderSnapshot.HashFile(LongPath.Combine(rig.Destination, name)));

        // L'utilisateur retire le fichier trop gros : tout le reste se termine, et lui figure dans le rapport.
        File.Delete(huge);
        Assert.Equal(EngineOutcome.Completed, rig.Run());
        var failure = Assert.Single(rig.Journal.ReadFailures());
        Assert.Equal((Reason.Vanished, "énorme.bin"), (failure.Reason, failure.Path));
        rig.AssertIdentical(directoryDates: false);
    }
}
