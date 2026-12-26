using System.Collections.Concurrent;
using System.Net;
using PcSwitch.Core.Platform;
using PcSwitch.Network;
using PcSwitch.Network.Sessions;

namespace PcSwitch.Tests;

/// <summary>La liaison entre les deux applications, sur une vraie connexion chiffrée.</summary>
public class ControlChannelTests
{
    private static readonly Identity Old = Identity.Create(), New = Identity.Create();
    private static readonly NetworkPath Loopback = new(new LoopbackNetworkView(0, 0).Adapters()[0], IPAddress.Loopback, LinkKind.Loopback, 0);

    private static (ControlChannel Near, ControlChannel Far, BlockingCollection<Message> Heard) Link()
    {
        var (near, far) = SocketPair.CreateSecure(Old, New);
        ControlChannel Channel(SecureStream stream) => new(new PeerConnection(stream, ConnectionKind.Control, Loopback), new SessionTimings());
        var (first, second) = (Channel(near), Channel(far));
        var heard = new BlockingCollection<Message>();
        second.Received += heard.Add;
        second.Start();
        return (first, second, heard);
    }

    private static void AssertFarewell(BlockingCollection<Message> heard, ControlChannel far)
    {
        Assert.True(heard.TryTake(out var message, 5000), "Rien reçu.");
        Assert.Equal(new Farewell(true), message);
        TwoPcs.Until(() => !far.IsOpen, "fermeture vue par l'autre PC");
    }

    /// <summary>L'utilisateur arrête tout à l'instant où la liaison se rétablit : l'autre PC doit quand même le savoir.</summary>
    [Fact]
    public void L_adieu_part_meme_si_la_liaison_vient_d_etre_etablie()
    {
        var (near, far, heard) = Link();
        Assert.True(near.Send(new Farewell(true)));
        near.CloseGently(TimeSpan.FromSeconds(3));
        Assert.False(near.IsOpen);
        AssertFarewell(heard, far);
        // Celui qui établissait la liaison continue sur sa lancée : sans effet.
        near.Start();
        Assert.False(near.Send(new Farewell(true)));
    }

    /// <summary>Wi-Fi saturé : les messages n'arrivent plus, mais les fichiers si. L'autre PC est donc bien là.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Le_contenu_des_fichiers_vaut_signe_de_vie(bool filesArrive)
    {
        var (near, far) = SocketPair.CreateSecure(Old, New);
        using var channel = new ControlChannel(new PeerConnection(near, ConnectionKind.Control, Loopback), new SessionTimings { SilenceLimit = TimeSpan.FromMilliseconds(600) });
        if (filesArrive) channel.OtherSigns = () => Environment.TickCount64;
        channel.Start();
        Thread.Sleep(1500);
        Assert.Equal(filesArrive, channel.IsOpen);
        far.Dispose();
    }

    /// <summary>Un transfert minuscule peut finir avant que la liaison ait fini de démarrer.</summary>
    [Fact]
    public void Fermer_pendant_le_demarrage_ne_plante_jamais()
    {
        for (int i = 0; i < 150; i++)
        {
            var (near, far, heard) = Link();
            near.Send(new Farewell(true));
            using var together = new Barrier(2);
            var closing = Task.Run(() =>
            {
                together.SignalAndWait();
                Thread.SpinWait(i * 20); // Tombe tantôt avant, tantôt pendant, tantôt après le démarrage.
                near.CloseGently(TimeSpan.FromSeconds(3));
            });
            together.SignalAndWait();
            near.Start();
            closing.GetAwaiter().GetResult();
            AssertFarewell(heard, far);
        }
    }
}
