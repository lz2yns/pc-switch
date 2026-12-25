using PcSwitch.Core;
using PcSwitch.Core.IO;

namespace PcSwitch.Tests;

/// <summary>Les erreurs réelles de Windows, telles que .NET les transmet, doivent être reconnues : la suite en dépend.</summary>
public class IoErrorsTests
{
    [Fact]
    public void Les_erreurs_de_Windows_gardent_leur_code()
    {
        using var area = new TestArea();
        string file = TestArea.Write(area.Root, "a.txt", "contenu");
        static int Code(Action action) => IoErrors.CodeOf(Assert.ThrowsAny<Exception>(action));

        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(IoErrors.SharingViolation, Code(() => File.OpenRead(file).Dispose()));
        Assert.Equal(IoErrors.FileExists, Code(() => new FileStream(file, FileMode.CreateNew).Dispose()));
        Assert.Equal(IoErrors.FileNotFound, Code(() => File.OpenRead(file + "x").Dispose()));
        Assert.Equal(IoErrors.PathNotFound, Code(() => File.OpenRead(Path.Combine(area.Root, "absent", "a.txt")).Dispose()));
        Assert.Equal(IoErrors.AccessDenied, Code(() => File.OpenRead(area.Root).Dispose()));

        using (var owner = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            owner.Lock(0, 4);
            using var reader = File.OpenHandle(file, share: FileShare.ReadWrite);
            int code = Code(() => RandomAccess.Read(reader, new byte[4], 0));
            Assert.Equal((IoErrors.LockViolation, Reason.Locked), (code, IoErrors.ReadReason(code)));
        }

        // Une vraie demande impossible : Windows la refuse sans rien écrire.
        using var full = File.Open(Path.Combine(area.Root, "trop grand.bin"), FileMode.CreateNew);
        var error = Assert.ThrowsAny<IOException>(() => full.SetLength(DiskSpace.FreeBytes(area.Root) + (50L << 30)));
        Assert.True(IoErrors.IsDiskFull(error), error.ToString());

        Assert.Equal(0, IoErrors.CodeOf(new IOException("sans code")));
        Assert.Equal(0, IoErrors.CodeOf(new InvalidOperationException()));
    }
}
