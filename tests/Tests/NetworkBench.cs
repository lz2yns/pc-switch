using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PcSwitch.Network;

namespace PcSwitch.Tests;

internal static class SocketPair
{
    public static (Socket Near, Socket Far) Create()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var near = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        near.Connect(listener.LocalEndPoint!);
        return (near, listener.Accept());
    }

    public static (SecureStream Old, SecureStream New) CreateSecure(Identity old, Identity @new)
    {
        var (near, far) = Create();
        var accept = Task.Run(() => SecureStream.Accept(far, @new, _ => true, TimeSpan.FromSeconds(10)));
        var client = SecureStream.Connect(near, old, null, TimeSpan.FromSeconds(10));
        return (client, accept.Result);
    }
}

public class NetworkBench(ITestOutputHelper output)
{
    /// <summary>TLS 1.3 change de clés tout seul après environ 16 Go : un transfert de 400 Go passe par là plusieurs fois.</summary>
    [Fact(Explicit = true)]
    public void Dix_huit_Go_sur_une_seule_connexion()
    {
        var (client, server) = SocketPair.CreateSecure(Identity.Create(), Identity.Create());
        const int blocks = 18 * 256;
        byte[] block = TestArea.Random(1, 4 << 20), got = new byte[4 << 20];
        var watch = Stopwatch.StartNew();
        var sender = Task.Factory.StartNew(() =>
        {
            for (int i = 0; i < blocks; i++)
            {
                BitConverter.TryWriteBytes(block, i);
                client.Write(block, 0, block.Length);
            }
        }, TaskCreationOptions.LongRunning);
        for (int i = 0; i < blocks; i++)
        {
            server.ReadExactly(got, 0, got.Length);
            if (BitConverter.ToInt32(got) != i || !got.AsSpan(4).SequenceEqual(block.AsSpan(4))) Assert.Fail($"Données différentes au bloc {i}");
        }
        sender.Wait();
        output.WriteLine($"18 Go en {watch.Elapsed.TotalSeconds:F0} s, contenu identique");
        client.Dispose();
        server.Dispose();
    }

    [Fact(Explicit = true)]
    public void Debit_chiffre()
    {
        var a = Identity.Create();
        var b = Identity.Create();
        var watch = Stopwatch.StartNew();
        var (client, server) = SocketPair.CreateSecure(a, b);
        output.WriteLine($"Mise en place : {watch.ElapsedMilliseconds} ms");
        Assert.Equal(b.Fingerprint, client.PeerFingerprint);
        Assert.Equal(a.Fingerprint, server.PeerFingerprint);
        const long total = 2L << 30;
        watch.Restart();
        var sender = Task.Run(() =>
        {
            byte[] block = TestArea.Random(1, 4 << 20);
            for (long sent = 0; sent < total; sent += block.Length) client.Write(block, 0, block.Length);
        });
        byte[] buffer = new byte[4 << 20];
        long received = 0;
        while (received < total) received += server.Read(buffer, 0, buffer.Length);
        sender.Wait();
        output.WriteLine($"Un flux : {total / 1048576.0 / watch.Elapsed.TotalSeconds:F0} Mo/s");
        client.Dispose();
        server.Dispose();

        var pairs = Enumerable.Range(0, 4).Select(_ => SocketPair.CreateSecure(a, b)).ToList();
        watch.Restart();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        Task.WaitAll([.. pairs.SelectMany(p => new[]
        {
            Task.Factory.StartNew(() => { byte[] block = TestArea.Random(1, 4 << 20); for (int i = 0; i < 256; i++) p.Old.Write(block, 0, block.Length); }, TaskCreationOptions.LongRunning),
            Task.Factory.StartNew(() => { byte[] into = new byte[4 << 20]; for (long got = 0; got < 1L << 30;) got += p.New.Read(into, 0, into.Length); }, TaskCreationOptions.LongRunning),
        })]);
        double seconds = watch.Elapsed.TotalSeconds;
        cpu = Process.GetCurrentProcess().TotalProcessorTime - cpu;
        output.WriteLine($"Quatre flux : {4096 / seconds:F0} Mo/s, {cpu.TotalSeconds * 1000 / 4096:F2} ms de processeur par Mo (deux PC confondus)");
        foreach (var (o, n) in pairs) { o.Dispose(); n.Dispose(); }
    }
}
