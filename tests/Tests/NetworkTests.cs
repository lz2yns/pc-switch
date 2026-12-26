using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PcSwitch.Core.Platform;
using PcSwitch.Network;

namespace PcSwitch.Tests;

internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public class SecureStreamTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public void Chacun_voit_l_empreinte_de_l_autre_et_les_donnees_passent()
    {
        Identity a = Identity.Create(), b = Identity.Create();
        var (client, server) = SocketPair.CreateSecure(a, b);
        using (client)
        using (server)
        {
            Assert.Equal(b.Fingerprint, client.PeerFingerprint);
            Assert.Equal(a.Fingerprint, server.PeerFingerprint);
            byte[] data = TestArea.Random(1, 300_000), got = new byte[data.Length];
            var write = Task.Run(() => client.Write(data));
            server.ReadExactly(got);
            write.Wait();
            Assert.Equal(data, got);
        }
    }

    [Fact]
    public void Refuse_un_certificat_different_de_celui_attendu()
    {
        Identity me = Identity.Create(), expected = Identity.Create(), impostor = Identity.Create();
        var (near, far) = SocketPair.Create();
        var server = Task.Run(() => SecureStream.Accept(far, impostor, _ => true, Limit));
        Assert.Throws<SecureConnectionException>(() => SecureStream.Connect(near, me, expected.Fingerprint, Limit));

        var (near2, far2) = SocketPair.Create();
        var refusing = Task.Run(() => SecureStream.Accept(far2, expected, f => f.AsSpan().SequenceEqual(me.Fingerprint), Limit));
        // Côté demandeur, le refus peut n'apparaître qu'à la première lecture.
        Assert.ThrowsAny<IOException>(() => { using var s = SecureStream.Connect(near2, impostor, expected.Fingerprint, Limit); s.ReadExactly(new byte[1]); });
        Assert.IsType<SecureConnectionException>(Assert.Throws<AggregateException>(() => refusing.Wait(Limit)).InnerException);
    }

    [Fact]
    public void Liaison_deja_fermee_signalee_comme_une_coupure_ordinaire()
    {
        var (near, far) = SocketPair.Create();
        near.Dispose();
        far.Dispose();
        Assert.Throws<SecureConnectionException>(() => SecureStream.Connect(near, Identity.Create(), null, Limit));
        Assert.Throws<SecureConnectionException>(() => SecureStream.Accept(far, Identity.Create(), _ => true, Limit));
    }

    /// <summary>Vérification croisée avec une autre implémentation : celle de Windows.</summary>
    [Fact]
    public async Task Parle_un_vrai_TLS_1_3_et_refuse_TLS_1_2()
    {
        var me = Identity.Create();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var raw = new CertificateRequest("CN=essai", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(raw.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);

        async Task<SslProtocols> Try(SslProtocols protocol)
        {
            var (near, far) = SocketPair.Create();
            var accept = Task.Run(() => SecureStream.Accept(far, me, _ => true, Limit));
            using var ssl = new SslStream(new NetworkStream(near, true), false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "pcswitch",
                EnabledSslProtocols = protocol,
                ClientCertificates = [certificate],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
                RemoteCertificateValidationCallback = (_, remote, _, _) => remote!.GetRawCertData().AsSpan().SequenceEqual(me.Certificate),
            });
            using var server = await accept;
            Assert.Equal(Identity.FingerprintOf(certificate.RawData), server.PeerFingerprint);
            await ssl.WriteAsync("bonjour"u8.ToArray());
            byte[] got = new byte[7];
            server.ReadExactly(got);
            Assert.Equal("bonjour"u8.ToArray(), got);
            return ssl.SslProtocol;
        }

        Assert.Equal(SslProtocols.Tls13, await Try(SslProtocols.Tls13));
#pragma warning disable SYSLIB0039 // Anciennes versions, justement à refuser.
        foreach (var old in new[] { SslProtocols.Tls12, SslProtocols.Tls11 }) await Assert.ThrowsAnyAsync<Exception>(() => Try(old));
#pragma warning restore SYSLIB0039
    }

    [Fact]
    public void Un_octet_modifie_en_route_coupe_la_connexion_sans_rien_livrer()
    {
        var (clientEnd, relayIn) = SocketPair.Create();
        var (relayOut, serverEnd) = SocketPair.Create();
        int position = 0, tamperAt = int.MaxValue;
        void Pump(Socket from, Socket to, bool tamper)
        {
            byte[] buffer = new byte[4096];
            try
            {
                for (int n; (n = from.Receive(buffer)) > 0;)
                {
                    if (tamper && position + n > tamperAt) buffer[Math.Clamp(tamperAt - position, 0, n - 1)] ^= 1;
                    if (tamper) position += n;
                    to.Send(buffer, n, SocketFlags.None);
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            to.Dispose();
        }
        Task.Run(() => Pump(relayIn, relayOut, true));
        Task.Run(() => Pump(relayOut, relayIn, false));
        var accept = Task.Run(() => SecureStream.Accept(serverEnd, Identity.Create(), _ => true, Limit));
        using var client = SecureStream.Connect(clientEnd, Identity.Create(), null, Limit);
        using var server = accept.Result;
        client.Write(new byte[1000]);
        server.ReadExactly(new byte[1000]);
        tamperAt = position + 500;
        client.Write(new byte[1000]);
        Assert.ThrowsAny<IOException>(() => server.ReadExactly(new byte[1000]));
    }

    [Fact]
    public void Un_correspondant_muet_est_abandonne()
    {
        var (_, far) = SocketPair.Create();
        var watch = Stopwatch.StartNew();
        Assert.Throws<SecureConnectionException>(() => SecureStream.Accept(far, Identity.Create(), _ => true, TimeSpan.FromMilliseconds(400)));
        Assert.InRange(watch.ElapsedMilliseconds, 300, 5000);
    }
}

public class PairingTests
{
    private readonly ManualTime _time = new();
    private readonly PairingDesk _desk;
    private readonly Identity _old = Identity.Create(), _new = Identity.Create();

    public PairingTests() => _desk = new PairingDesk(_time);

    private static string Wrong(string code) => code == "000000" ? "111111" : "000000";

    private (Task<PairingResult> Old, Task<PairingResult> New) Try(string code)
    {
        var (o, n) = SocketPair.CreateSecure(_old, _new);
        return (Task.Run(() => PairingProtocol.RunAsOldPc(o, _old, o.PeerFingerprint, code, "VIEUX-PC", default)),
                Task.Run(() => PairingProtocol.ProveAsNewPc(n, _new, n.PeerFingerprint, _desk, "PC-NEUF")));
    }

    private static PairingFailure FailureOf(Task task) => ((PairingException)Assert.Throws<AggregateException>(() => task.Wait(20_000)).InnerException!).Failure;

    [Fact]
    public void Le_bon_code_associe_et_ne_sert_qu_une_fois()
    {
        string code = _desk.Code;
        Assert.Matches("^[0-9]{6}$", code);
        var (o, n) = Try(code);
        Assert.Equal("PC-NEUF", o.Result.PeerName);
        Assert.Equal("VIEUX-PC", n.Result.PeerName);
        Assert.Equal(_new.Fingerprint, o.Result.PeerFingerprint);
        Assert.Equal(_old.Fingerprint, n.Result.PeerFingerprint);
        Assert.NotEqual(code, _desk.Code);
    }

    [Fact]
    public void Trois_mauvais_codes_changent_le_code_et_imposent_une_attente()
    {
        string code = _desk.Code;
        int changes = 0;
        _desk.CodeChanged += () => changes++;
        for (int i = 1; i <= 3; i++)
        {
            Assert.Equal(code, _desk.Code);
            var (o, n) = Try(Wrong(code));
            Assert.Equal(PairingFailure.WrongCode, FailureOf(o));
            Assert.Equal(PairingFailure.WrongCode, FailureOf(n));
        }
        Assert.NotEqual(code, _desk.Code);
        Assert.Equal(1, changes);

        // Le bon code est refusé tant que l'attente n'est pas finie.
        var (blocked, _) = Try(_desk.Code);
        Assert.Equal(PairingFailure.TooManyFailures, FailureOf(blocked));
        _time.Advance(TimeSpan.FromSeconds(6));
        var (ok, _) = Try(_desk.Code);
        Assert.Equal("PC-NEUF", ok.Result.PeerName);
    }

    [Fact]
    public void Le_code_expire_apres_cinq_minutes()
    {
        string code = _desk.Code;
        _time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Equal(code, _desk.Code);
        Assert.InRange(_desk.TimeLeft.TotalSeconds, 0.5, 1);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.NotEqual(code, _desk.Code);
        var (o, _) = Try(code);
        Assert.Equal(PairingFailure.WrongCode, FailureOf(o));
    }

    [Fact]
    public void Abandonner_en_cours_de_route_compte_comme_un_echec()
    {
        string code = _desk.Code;
        for (int i = 0; i < 3; i++)
        {
            var (o, n) = SocketPair.CreateSecure(_old, _new);
            var server = Task.Run(() => PairingProtocol.ProveAsNewPc(n, _new, n.PeerFingerprint, _desk, "PC-NEUF"));
            Thread.Sleep(50);
            o.Dispose();
            Assert.Equal(PairingFailure.ConnectionLost, FailureOf(server));
        }
        Assert.NotEqual(code, _desk.Code);
    }

    [Fact]
    public void Un_intermediaire_qui_relaie_l_echange_est_demasque()
    {
        // L'attaquant connaît même… rien : il relaie fidèlement tous les messages entre les deux PC, avec ses propres certificats.
        Identity attacker = Identity.Create();
        var (oldEnd, attackerFacingOld) = SocketPair.CreateSecure(_old, attacker);
        var (attackerFacingNew, newEnd) = SocketPair.CreateSecure(attacker, _new);
        static void Pump(Stream from, Stream to)
        {
            byte[] buffer = new byte[8192];
            try
            {
                for (int n; (n = from.Read(buffer)) > 0;) to.Write(buffer, 0, n);
            }
            catch (IOException) { }
            to.Dispose();
        }
        Task.Run(() => Pump(attackerFacingOld, attackerFacingNew));
        Task.Run(() => Pump(attackerFacingNew, attackerFacingOld));
        string code = _desk.Code;
        var server = Task.Run(() => PairingProtocol.ProveAsNewPc(newEnd, _new, newEnd.PeerFingerprint, _desk, "PC-NEUF"));
        var client = Task.Run(() => PairingProtocol.RunAsOldPc(oldEnd, _old, oldEnd.PeerFingerprint, code, "VIEUX-PC", default));
        Assert.Equal(PairingFailure.WrongCode, FailureOf(server));
        Assert.Contains(FailureOf(client), new[] { PairingFailure.WrongCode, PairingFailure.ConnectionLost });
    }

    [Fact]
    public void L_association_reussit_a_tous_les_coups()
    {
        // Les nombres échangés sont tirés au hasard : une erreur de codage ne se verrait qu'une fois sur deux, ou sur 256.
        Parallel.For(0, 60, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            var desk = new PairingDesk();
            string code = desk.Code;
            var (near, far) = PcSwitch.Core.Engine.MemoryDuplex.Create();
            var server = Task.Factory.StartNew(() => PairingProtocol.ProveAsNewPc(far, _new, _old.Fingerprint, desk, "N"), TaskCreationOptions.LongRunning);
            Assert.Equal("N", PairingProtocol.RunAsOldPc(near, _old, _new.Fingerprint, code, "V", default).PeerName);
            Assert.Equal("V", server.Result.PeerName);
        });
    }

    [Fact]
    public void Les_codes_sont_varies()
    {
        var codes = Enumerable.Range(0, 300).Select(_ => new PairingDesk().Code).ToList();
        Assert.True(codes.Distinct().Count() > 295);
        Assert.All(codes, c => Assert.Equal(6, c.Length));
    }

    [Fact]
    public void L_association_enregistree_est_chiffree_par_Windows()
    {
        using var area = new TestArea();
        string file = Path.Combine(area.Root, "a.bin");
        ProtectedFile.Save(file, new Secret("clé très privée"));
        Assert.DoesNotContain("priv", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        Assert.Equal("clé très privée", ProtectedFile.Load<Secret>(file)!.Value);
        byte[] damaged = File.ReadAllBytes(file);
        damaged[^20] ^= 1;
        File.WriteAllBytes(file, damaged);
        Assert.Null(ProtectedFile.Load<Secret>(file));
        ProtectedFile.Delete(file);
        Assert.Null(ProtectedFile.Load<Secret>(file));
    }

    private sealed record Secret(string Value);
}

public class ListenerTests : IDisposable
{
    private readonly LoopbackNetworkView _network;
    private readonly Identity _old = Identity.Create(), _new = Identity.Create();
    private readonly PairingDesk _desk = new();
    private readonly NewPcListener _listener;
    private readonly NetworkPath _path;

    public ListenerTests()
    {
        _network = new LoopbackNetworkView(0, 0);
        _listener = new NewPcListener(_network, _new, _desk, "PC-NEUF");
        _listener.Start();
        _path = new NetworkPath(_network.Adapters()[0], IPAddress.Loopback, LinkKind.Loopback, 0);
    }

    public void Dispose() => _listener.Dispose();

    private Task<(PairingResult Result, NetworkPath Path)> PairAsync(string code, Identity? me = null, CancellationToken ct = default) =>
        Task.Run(() => OldPcConnector.Pair([_path], _listener.Port, me ?? _old, code, "VIEUX-PC", null, ct));

    private PeerConnection Open(Identity me, Guid session, ConnectionKind kind = ConnectionKind.Control) =>
        OldPcConnector.Open([_path], _listener.Port, me, _new.Fingerprint, kind, session, default);

    [Fact]
    public async Task Rien_n_est_accepte_sans_le_clic_puis_seul_l_ancien_PC_associe_entre()
    {
        var asked = new TaskCompletionSource<PairingRequest>();
        _listener.PairingRequested += asked.SetResult;
        var connected = new System.Collections.Concurrent.BlockingCollection<PeerConnection>();
        _listener.Connected += connected.Add;

        var pairing = PairAsync(_desk.Code);
        var request = await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("VIEUX-PC", request.PeerName);
        await Task.Delay(300);
        Assert.False(pairing.IsCompleted);
        Assert.False(_listener.IsPaired);

        var mine = request.Accept()!;
        var (theirs, _) = await pairing;
        Assert.Equal(mine.SessionId, theirs.SessionId);
        Assert.NotEqual(Guid.Empty, theirs.SessionId);

        using var control = Open(_old, theirs.SessionId);
        Assert.True(connected.TryTake(out var server, 5000));
        Assert.Equal(ConnectionKind.Control, server!.Kind);
        control.Stream.Write([42]);
        Assert.Equal(42, server.Stream.ReadByte());

        // Un autre PC, ou un autre transfert, reste dehors.
        Assert.ThrowsAny<Exception>(() => { using var c = Open(Identity.Create(), theirs.SessionId); c.Stream.ReadExactly(new byte[1]); });
        Assert.ThrowsAny<IOException>(() => { using var c = Open(_old, Guid.NewGuid()); c.Stream.ReadExactly(new byte[1]); });
        await Assert.ThrowsAsync<PairingException>(() => PairAsync(_desk.Code, Identity.Create()));
        Assert.False(connected.TryTake(out _, 200));
    }

    [Fact]
    public async Task Sans_association_aucune_connexion_de_donnees()
    {
        bool any = false;
        _listener.Connected += _ => any = true;
        Assert.ThrowsAny<IOException>(() => { using var c = Open(_old, Guid.Empty, ConnectionKind.Data); c.Stream.ReadExactly(new byte[1]); });
        await Task.Delay(100);
        Assert.False(any);
    }

    [Fact]
    public async Task Refuser_ou_partir_avant_la_reponse()
    {
        var requests = new System.Collections.Concurrent.BlockingCollection<PairingRequest>();
        _listener.PairingRequested += requests.Add;
        var refused = PairAsync(_desk.Code);
        Assert.True(requests.TryTake(out var first, 10_000));
        first!.Refuse();
        Assert.Equal(PairingFailure.RefusedByUser, (await Assert.ThrowsAsync<PairingException>(() => refused)).Failure);

        using var cancel = new CancellationTokenSource();
        Task<(PairingResult, NetworkPath)> leaving;
        PairingRequest? second = null;
        while (true)
        {
            leaving = PairAsync(_desk.Code, ct: cancel.Token);
            TwoPcs.Until(() => requests.TryTake(out second) || leaving.IsCompleted, "deuxième demande", 10);
            if (second is not null) break;
            // La place se libère quand l'ancien PC a raccroché : un essai lancé dans la même milliseconde peut la trouver encore prise.
            Assert.Equal(PairingFailure.Busy, (await Assert.ThrowsAsync<PairingException>(() => leaving)).Failure);
        }
        var withdrawn = new TaskCompletionSource();
        second.Withdrawn += withdrawn.SetResult;
        cancel.Cancel();
        await withdrawn.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
        Assert.Null(second.Accept());
        Assert.False(_listener.IsPaired);
    }

    [Fact]
    public async Task Un_seul_essai_a_la_fois()
    {
        var requests = new System.Collections.Concurrent.BlockingCollection<PairingRequest>();
        _listener.PairingRequested += requests.Add;
        var first = PairAsync(_desk.Code);
        Assert.True(requests.TryTake(out var request, 10_000));
        Assert.Equal(PairingFailure.Busy, (await Assert.ThrowsAsync<PairingException>(() => PairAsync(_desk.Code, Identity.Create()))).Failure);
        request!.Accept();
        await first;
    }

    [Fact]
    public async Task Versions_differentes_message_clair()
    {
        var (near, stream) = (new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp), (SecureStream?)null);
        near.Connect(IPAddress.Loopback, _listener.Port);
        var failure = new TaskCompletionSource<PairingFailure>();
        _listener.PairingFailed += f => failure.TrySetResult(f);
        stream = SecureStream.Connect(near, _old, null, TimeSpan.FromSeconds(5));
        byte[] greeting = new byte[19];
        greeting[0] = (byte)ConnectionKind.Pairing;
        greeting[1] = 99;
        stream.Write(greeting);
        Assert.Equal(PairingFailure.VersionMismatch, await failure.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(PairingFailure.VersionMismatch, Assert.Throws<PairingException>(() => PairingProtocol.RunAsOldPc(stream, _old, stream.PeerFingerprint, "123456", "x", default)).Failure);
        stream.Dispose();
    }
}

public class DiscoveryTests
{
    private static LocalAdapter Adapter(string ip, int prefix, LinkKind kind, long speed = 1_000_000_000) => new(kind.ToString(), IPAddress.Parse(ip), prefix, kind, speed);

    private sealed class FakeNetwork(params LocalAdapter[] adapters) : INetworkView
    {
        public IReadOnlyList<LocalAdapter> Adapters() => adapters;
        public IPAddress ListenAddress => IPAddress.Loopback;
        public int TcpPort => 0;
        public int UdpPort => 0;
    }

    [Fact]
    public void Prefere_le_cable_au_Wi_Fi_et_evite_les_cartes_virtuelles()
    {
        var network = new FakeNetwork(Adapter("192.168.1.10", 24, LinkKind.WiFi), Adapter("192.168.1.11", 24, LinkKind.Ethernet),
            Adapter("169.254.7.7", 16, LinkKind.Ethernet, 2_500_000_000), Adapter("192.168.56.1", 24, LinkKind.Virtual, 10_000_000_000));
        var pc = new Announcement(Guid.NewGuid(), "NEUF", 47810, WaitingFor.Code,
        [
            new("192.168.1.20", 24, LinkKind.WiFi, 1_000_000_000), new("192.168.1.21", 24, LinkKind.Ethernet, 1_000_000_000),
            new("169.254.9.9", 16, LinkKind.Ethernet, 2_500_000_000), new("192.168.56.2", 24, LinkKind.Virtual, 10_000_000_000), new("10.8.0.4", 24, LinkKind.Virtual, 0),
        ]);
        var paths = Paths.Combine(network, pc, []);
        Assert.Equal("169.254.9.9", paths[0].Remote.ToString());
        Assert.Equal(("192.168.1.11", "192.168.1.21"), (paths[1].Local.Address.ToString(), paths[1].Remote.ToString()));
        Assert.Equal(LinkKind.Ethernet, paths[1].Kind);
        Assert.Equal(LinkKind.WiFi, paths[2].Kind);
        Assert.Equal(LinkKind.Virtual, paths[^1].Kind);
        Assert.DoesNotContain(paths, p => p.Remote.ToString() == "10.8.0.4"); // Pas sur un réseau commun.
    }

    [Theory]
    [InlineData("192.168.1.10", 24, "192.168.1.200", true)]
    [InlineData("192.168.1.10", 24, "192.168.2.1", false)]
    [InlineData("192.168.1.10", 24, "8.8.8.8", false)]
    [InlineData("169.254.10.1", 16, "169.254.200.3", true)]
    [InlineData("10.0.0.5", 32, "10.0.0.5", false)]
    [InlineData("1.2.3.4", 0, "8.8.8.8", false)]
    public void Reconnait_le_reseau_local(string mine, int prefix, string other, bool expected) =>
        Assert.Equal(expected, Adapter(mine, prefix, LinkKind.Ethernet).Contains(IPAddress.Parse(other)));

    [Fact]
    public void Adresse_de_diffusion()
    {
        Assert.Equal("192.168.1.255", Adapter("192.168.1.10", 24, LinkKind.Ethernet).Broadcast.ToString());
        Assert.Equal("169.254.255.255", Adapter("169.254.1.2", 16, LinkKind.Ethernet).Broadcast.ToString());
        Assert.True(Adapter("169.254.1.2", 16, LinkKind.Ethernet).IsSelfAssigned);
    }

    [Fact]
    public async Task Trouve_le_nouveau_PC_tout_seul()
    {
        using var probe = DiscoveryProtocol.Bind(IPAddress.Loopback, 0);
        int port = ((IPEndPoint)probe.LocalEndPoint!).Port;
        probe.Dispose();
        var network = new LoopbackNetworkView(5000, port);
        var id = Guid.NewGuid();
        var found = new TaskCompletionSource<DiscoveredPc>();
        using var client = new DiscoveryClient(network);
        client.Changed += () => { if (client.Found.Count > 0) found.TrySetResult(client.Found[0]); };
        client.Start();
        await Task.Delay(300);
        Assert.Empty(client.Found);
        using var responder = new DiscoveryResponder(network, () => new Announcement(id, "PC-NEUF", 5000, WaitingFor.Code, [new("127.0.0.1", 8, LinkKind.Loopback, 0)]));
        responder.Start();
        var pc = await found.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert.Equal((id, "PC-NEUF", 5000), (pc.Announcement.Id, pc.Announcement.Name, pc.Announcement.Port));
        Assert.Equal(IPAddress.Loopback, pc.Paths[0].Remote);
    }

    [Fact]
    public void Ignore_les_paquets_invalides_et_nettoie_les_noms()
    {
        Assert.Null(DiscoveryProtocol.ReadAnswer("n'importe quoi"u8));
        Assert.Null(DiscoveryProtocol.ReadAnswer("PCSWITCH1!{"u8));
        Assert.Null(DiscoveryProtocol.ReadAnswer("PCSWITCH1!null"u8));
        Assert.Null(DiscoveryProtocol.ReadAnswer("PCSWITCH1!{\"Name\":\"x\",\"Port\":99999,\"Addresses\":[]}"u8));
        Assert.Equal("PC sans nom", PeerNames.Clean("\u202E\n"));
        Assert.Equal(40, PeerNames.Clean(new string('x', 5000)).Length);
        Assert.Equal("PC-DE-ZOÉ", PeerNames.Clean("PC-DE-\u202EZOÉ"));
    }

    [Fact]
    public void Les_cartes_de_ce_PC_sont_reconnues()
    {
        var adapters = new WindowsNetworkView().Adapters();
        Assert.All(adapters, a => Assert.NotEqual("127.0.0.1", a.Address.ToString()));
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join('\n', adapters.Select(a => $"{a.Name} : {a.Kind}, préfixe {a.PrefixLength}, {a.BitsPerSecond / 1_000_000} Mbit/s")));
        foreach (var a in adapters.Where(a => a.Name.Contains("Wi-Fi"))) Assert.Equal(LinkKind.WiFi, a.Kind);
    }
}

public class FirewallTests
{
    private sealed class FakeRules : IFirewallRules
    {
        public int Added, Removed;
        public bool Fail;
        public void Add() { if (Fail) throw new UnauthorizedAccessException(); Added++; }
        public void Remove() => Removed++;
    }

    [Theory]
    [InlineData(false, true, 1)]  // fin normale
    [InlineData(false, false, 1)] // application fermée sans transfert en cours
    [InlineData(true, false, 0)]  // application fermée en plein transfert : on garde pour la reprise
    [InlineData(true, true, 1)]   // transfert terminé
    public async Task L_acces_est_referme_au_bon_moment(bool transferRunning, bool removeExplicitly, int expectedRemovals)
    {
        var rules = new FakeRules();
        Task<int>? helper = null;
        var session = await FirewallHelper.Session.OpenAsync(name => helper = Task.Run(() => FirewallHelper.Run(name, rules)));
        Assert.Equal((1, 0), (rules.Added, rules.Removed));
        session!.KeepIfInterrupted = transferRunning;
        if (removeExplicitly) Assert.True(await session.RemoveAsync());
        session.Dispose();
        await helper!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expectedRemovals, rules.Removed);
    }

    [Fact]
    public async Task Refus_ou_echec_de_l_autorisation()
    {
        Assert.Null(await FirewallHelper.Session.OpenAsync(_ => throw new System.ComponentModel.Win32Exception(1223)));
        var rules = new FakeRules { Fail = true };
        await Assert.ThrowsAsync<IOException>(() => FirewallHelper.Session.OpenAsync(name => Task.Run(() => FirewallHelper.Run(name, rules))));
    }

    /// <summary>Prépare la règle sans l'ajouter : rien n'est modifié sur ce PC.</summary>
    [Fact]
    public void La_regle_est_limitee_a_l_application_et_au_reseau_local()
    {
        var firewall = new WindowsFirewallRules(@"C:\Outils\PC Switch.exe", NewPcListener.FirewallPorts(47810), "47811");
        dynamic rule = firewall.Describe(6, NewPcListener.FirewallPorts(47810));
        Assert.Equal(@"C:\Outils\PC Switch.exe", (string)rule.ApplicationName, ignoreCase: true);
        Assert.Equal(["LocalSubnet", "169.254.0.0/255.255.0.0"], ((string)rule.RemoteAddresses).Split(',').OrderDescending());
        Assert.Equal("47810,47812-47820", (string)rule.LocalPorts);
        Assert.Equal(0x7FFFFFFF, (int)rule.Profiles); // privé, domaine et public
        Assert.Equal((1, 1), ((int)rule.Direction, (int)rule.Action));
        Assert.False((bool)rule.EdgeTraversal);
        Assert.NotEqual(FirewallStatus.Unknown, firewall.Check());
    }
}
