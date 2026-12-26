using System.Net;
using System.Net.Sockets;
using PcSwitch.Core;
using PcSwitch.Core.Platform;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.Tests;

/// <summary>La liaison ne se coupe pas pour rien, et revient toujours tant que les deux PC sont là.</summary>
public class LinkTests : SessionTestBase
{
    /// <summary>Mêmes proportions que dans l'application, cinq fois plus vite.</summary>
    private static readonly SessionTimings Quick = new()
    {
        PingEvery = TimeSpan.FromMilliseconds(400),
        DoubtAfter = TimeSpan.FromMilliseconds(1200),
        SilenceLimit = TimeSpan.FromSeconds(6),
        RetryConnect = TimeSpan.FromMilliseconds(300),
        StatusEvery = TimeSpan.FromMilliseconds(100),
        SearchEverywhereEvery = TimeSpan.FromSeconds(1),
    };

    private static int FreeUdpPort()
    {
        using var probe = DiscoveryProtocol.Bind(IPAddress.Loopback, 0);
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }

    /// <summary>Premier d'une série de ports libres, comme ceux que l'application essaie à tour de rôle.</summary>
    private static int FreeTcpPorts()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return Math.Min(((IPEndPoint)probe.LocalEndPoint!).Port, 65_000);
    }

    /// <summary>Compte les coupures vues par l'un ou l'autre PC.</summary>
    private static int CountCuts(TwoPcs pcs, Action during)
    {
        int cuts = 0;
        void Note(bool connected)
        {
            if (!connected) Interlocked.Increment(ref cuts);
        }
        void OldChanged() => Note(pcs.Old.IsConnected);
        void NewChanged() => Note(pcs.New.IsConnected);
        pcs.Old.Changed += OldChanged;
        pcs.New.Changed += NewChanged;
        during();
        pcs.Old.Changed -= OldChanged;
        pcs.New.Changed -= NewChanged;
        return cuts;
    }

    private static void UntilCopying(TwoPcs pcs) => TwoPcs.Until(() => pcs.New.Progress.DoneBytes > 3_000_000, "début de la copie");

    /// <summary>Un Wi-Fi peut rester figé une vingtaine de secondes, puis repartir : personne ne doit voir de coupure.</summary>
    [Fact]
    public void Un_reseau_fige_un_moment_ne_coupe_pas_la_liaison()
    {
        using var pcs = WithData(largeMb: 60);
        pcs.Timings = Quick;
        pcs.Pair();
        pcs.Begin();
        UntilCopying(pcs);
        int cuts = CountCuts(pcs, () =>
        {
            pcs.Cable.Freeze();
            Thread.Sleep(4_000);
            pcs.Cable.Unfreeze();
            pcs.UntilFinished();
        });
        Assert.Equal(0, cuts);
        pcs.AssertIdentical();
    }

    /// <summary>L'ancienne liaison est morte sans prévenir, mais une nouvelle passerait : la relève n'attend pas la limite.</summary>
    [Fact]
    public void Une_liaison_muette_est_remplacee_avant_d_etre_declaree_perdue()
    {
        using var pcs = WithData(largeMb: 60);
        pcs.Timings = Quick with { SilenceLimit = TimeSpan.FromMinutes(1) };
        pcs.Pair();
        pcs.Begin();
        UntilCopying(pcs);
        int cuts = CountCuts(pcs, () =>
        {
            pcs.Cable.LoseExisting();
            TwoPcs.Until(() => pcs.IsFinished, "reprise par la deuxième liaison", 25);
        });
        Assert.Equal(0, cuts);
        pcs.AssertIdentical();
    }

    /// <summary>Un disque externe endormi peut faire attendre bien plus longtemps que la limite de silence.</summary>
    [Fact]
    public void Un_nouveau_PC_lent_a_se_presenter_garde_sa_liaison()
    {
        using var pcs = WithData(20, 1);
        pcs.Timings = Quick with { DoubtAfter = TimeSpan.FromMilliseconds(800), SilenceLimit = TimeSpan.FromMilliseconds(1500) };
        pcs.DescribeDelay = TimeSpan.FromSeconds(4);
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.IsConnected && pcs.New.IsConnected, "liaison");
        Assert.Equal(0, CountCuts(pcs, () => TwoPcs.Until(() => pcs.Old.Peer is not null, "présentations", 15)));
    }

    /// <summary>Disque débranché, dossier interdit… : une présentation ratée ne coupe rien et n'arrête pas l'application.</summary>
    [Fact]
    public void Une_presentation_ratee_ne_coupe_pas_la_liaison()
    {
        using var pcs = WithData(20, 1);
        pcs.Timings = Quick;
        bool readable = false;
        pcs.NewDescribes = () =>
        {
            if (!Volatile.Read(ref readable)) throw new InvalidOperationException("disque illisible");
        };
        pcs.OldDescribes = () => throw new InvalidOperationException("Steam illisible");
        pcs.Pair();
        // L'ancien PC ne peut rien commencer sans cette présentation : elle arrive, même vide.
        TwoPcs.Until(() => pcs.Old.Peer is not null && pcs.New.Peer is not null, "présentations", 5);
        Assert.Empty(pcs.Old.Peer!.Drives);
        Assert.False(pcs.Old.IsMute);
        Volatile.Write(ref readable, true);
        TwoPcs.Until(() => pcs.Old.Peer!.Drives.Count > 0, "disques, dès qu'ils se lisent", 15);
        pcs.Begin();
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

    /// <summary>Un disque en panne peut ne jamais répondre, sans même donner d'erreur.</summary>
    [Fact]
    public void Un_disque_qui_ne_repond_jamais_n_empeche_pas_de_commencer()
    {
        using var pcs = WithData(20, 1);
        using var never = new ManualResetEventSlim();
        pcs.Timings = Quick with { IntroduceWithin = TimeSpan.FromMilliseconds(500) };
        pcs.NewDescribes = () => never.Wait(TestContext.Current.CancellationToken);
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null, "présentation", 5);
        int cuts = CountCuts(pcs, () =>
        {
            pcs.Begin();
            pcs.UntilFinished();
        });
        never.Set();
        Assert.Equal(0, cuts);
        pcs.AssertIdentical();
    }

    /// <summary>
    /// Le nouveau PC ne peut pas créer son journal. Couper la liaison ferait répéter la demande, donc la panne, sans fin :
    /// il le dit, et l'on peut réessayer.
    /// </summary>
    [Fact]
    public void Un_depart_impossible_est_explique_sans_couper_la_liaison()
    {
        using var pcs = WithData(20, 1);
        pcs.Timings = Quick;
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null, "présentation");
        Directory.CreateDirectory(pcs.NewFiles.Journal);
        int cuts = CountCuts(pcs, () =>
        {
            pcs.Begin();
            TwoPcs.Until(() => pcs.Old.Problem is not null, "explication", 10);
            Assert.Equal(StartProblemKind.CannotWrite, pcs.Old.Problem!.Kind);
            Directory.Delete(pcs.NewFiles.Journal);
            pcs.Begin();
            pcs.UntilFinished();
        });
        Assert.Equal(0, cuts);
        pcs.AssertIdentical();
    }

    /// <summary>Comme l'ancienne version quand sa présentation échouait : elle décrochait, puis raccrochait, sans rien dire.</summary>
    [Fact]
    public void Un_nouveau_PC_qui_raccroche_toujours_est_distingue_d_un_reseau_coupe()
    {
        using var pcs = WithData(20, 1);
        pcs.Direct = true;
        pcs.Timings = Quick;
        pcs.Network = new LoopbackNetworkView(FreeTcpPorts(), FreeUdpPort());
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null, "présentation");
        Assert.False(pcs.Old.IsMute);
        int port = pcs.Host.Port;
        pcs.Host.Dispose();
        TwoPcs.Until(() => !pcs.Old.IsConnected, "coupure");
        Assert.False(pcs.Old.IsMute); // Simple coupure.

        var saved = ProtectedFile.Load<SavedSession>(pcs.NewFiles.Association)!;
        using (var rude = new NewPcListener(new LoopbackNetworkView(port, 0), saved.Me, new PairingDesk(), "PC-NEUF"))
        {
            rude.Trust(saved.SessionId, saved.PeerFingerprint);
            rude.Connected += c => c.Dispose();
            rude.Start();
            TwoPcs.Until(() => pcs.Old.IsMute, "nouveau PC muet", 15);
        }
        pcs.StartNew();
        TwoPcs.Until(() => pcs.Old.IsConnected && !pcs.Old.IsMute, "tout est rentré dans l'ordre", 15);
    }

    /// <summary>Le port habituel était pris à la réouverture, et la recherche automatique ne passe pas.</summary>
    [Fact]
    public void Le_nouveau_PC_rouvert_sur_un_autre_port_est_retrouve()
    {
        using var pcs = WithData();
        pcs.Direct = true;
        pcs.Timings = Quick;
        pcs.Network = new LoopbackNetworkView(FreeTcpPorts(), FreeUdpPort());
        pcs.Pair();
        pcs.Begin();
        UntilCopying(pcs);
        int before = pcs.Host.Port;
        pcs.Host.Dispose();
        using var other = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        other.Bind(new IPEndPoint(IPAddress.Loopback, before));
        pcs.StartNew();
        Assert.NotEqual(before, pcs.Host.Port);
        pcs.UntilFinished();
        pcs.AssertIdentical();
    }

    /// <summary>Une adresse par PC sur le même petit réseau. Les appels à tout le monde n'y arrivent pas, comme sur certaines box.</summary>
    private sealed class OneAddress(string address, int udp) : INetworkView
    {
        public IReadOnlyList<LocalAdapter> Adapters() => [new LocalAdapter("Wi-Fi", IPAddress.Parse(address), 24, LinkKind.WiFi, Random.Shared.Next(1, 600) * 1_000_000L)];
        public IPAddress ListenAddress => IPAddress.Parse(address);
        public int TcpPort => 0;
        public int UdpPort => udp;
    }

    [Fact]
    public void Le_nouveau_PC_est_retrouve_quand_la_box_lui_donne_une_autre_adresse()
    {
        using var pcs = WithData();
        int udp = FreeUdpPort();
        pcs.Direct = true;
        pcs.Timings = Quick;
        pcs.Network = new OneAddress("127.0.7.1", udp);
        pcs.NewNetwork = new OneAddress("127.0.7.40", udp);
        pcs.Discovery = new DiscoveryClient(pcs.Network);
        pcs.Discovery.Start();
        pcs.Pair();
        pcs.Begin();
        UntilCopying(pcs);
        pcs.Host.Dispose();
        pcs.NewNetwork = new OneAddress("127.0.7.90", udp);
        pcs.StartNew();
        pcs.UntilFinished();
        Assert.Equal("127.0.7.90", pcs.Old.Path!.Remote.ToString());
        pcs.AssertIdentical();
    }

    /// <summary>L'association a été annulée sur le nouveau PC : l'ancien doit le dire, au lieu d'attendre pour toujours.</summary>
    [Fact]
    public void Une_association_effacee_sur_le_nouveau_PC_se_voit_sur_l_ancien()
    {
        using var pcs = WithData(20, 1);
        pcs.Timings = Quick;
        pcs.Network = new LoopbackNetworkView(0, FreeUdpPort());
        pcs.Discovery = new DiscoveryClient(pcs.Network);
        pcs.Discovery.Start();
        pcs.Pair();
        TwoPcs.Until(() => pcs.Old.Peer is not null, "présentations");
        Assert.False(pcs.Old.NeedsNewCode);
        pcs.Host.Dispose();
        pcs.NewFiles.DeleteAll();
        pcs.StartNew();
        TwoPcs.Until(() => pcs.Old.NeedsNewCode, "association à refaire");
        Assert.False(pcs.Old.IsConnected);
        Assert.True(File.Exists(pcs.OldFiles.Association)); // Rien n'est effacé ici sans l'accord de l'utilisateur.
    }

    /// <summary>
    /// Avec les vrais délais de l'application : une minute de réseau très capricieux (arrêts de 1 à 20 s, coupures nettes,
    /// liaisons mortes sans prévenir). Long, donc à lancer exprès.
    /// </summary>
    [Fact(Explicit = true)]
    public void Endurance_sur_un_reseau_capricieux()
    {
        using var pcs = WithData(smallFiles: 3_000, largeMb: 1_500);
        pcs.Timings = new SessionTimings();
        pcs.Pair();
        pcs.Begin();
        UntilCopying(pcs);
        var random = new Random(20261226);
        long end = Environment.TickCount64 + 60_000;
        int events = 0;
        while (Environment.TickCount64 < end && pcs.New.Phase == TransferPhase.Copying)
        {
            Thread.Sleep(random.Next(200, 1_500));
            switch (random.Next(3))
            {
                case 0:
                    pcs.Cable.Freeze();
                    Thread.Sleep(random.Next(1_000, 20_000));
                    pcs.Cable.Unfreeze();
                    break;
                case 1:
                    pcs.Cable.Cut();
                    break;
                default:
                    pcs.Cable.LoseExisting();
                    break;
            }
            events++;
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{events} incidents, {pcs.New.Progress.DoneBytes / 1_000_000} Mo copiés pendant la tempête");
        TwoPcs.Until(() => pcs.IsFinished, "fin du transfert", 90);
        pcs.AssertIdentical();
    }
}
