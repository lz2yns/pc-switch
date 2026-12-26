using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using PcSwitch.Core;

namespace PcSwitch.Network;

public enum LinkKind
{
    Unknown = 0,
    Ethernet = 1,
    WiFi = 2,

    /// <summary>Carte simulée par un logiciel (machine virtuelle, VPN…) ou Bluetooth : à n'utiliser qu'en dernier recours.</summary>
    Virtual = 3,

    /// <summary>Le PC avec lui-même (essais sur une seule machine).</summary>
    Loopback = 4,
}

/// <summary>Une carte réseau active de ce PC, avec une de ses adresses IPv4.</summary>
public sealed record LocalAdapter(string Name, IPAddress Address, int PrefixLength, LinkKind Kind, long BitsPerSecond)
{
    /// <summary>Adresse que Windows se donne tout seul quand aucun appareil n'en distribue : câble direct entre les deux PC.</summary>
    public bool IsSelfAssigned => Address.GetAddressBytes() is [169, 254, ..];

    private uint Mask => PrefixLength == 0 ? 0 : uint.MaxValue << (32 - PrefixLength);

    public IPAddress Broadcast => FromUInt(ToUInt(Address) | ~Mask);

    /// <summary>Toutes les autres adresses possibles de ce réseau, hors diffusion.</summary>
    public IEnumerable<IPAddress> Others()
    {
        uint mine = ToUInt(Address), first = (mine & Mask) + 1, last = (mine | ~Mask) - 1;
        for (uint other = first; other <= last; other++)
            if (other != mine) yield return FromUInt(other);
    }

    /// <summary>L'adresse est-elle sur le même réseau local que cette carte (donc joignable sans passer par Internet) ?</summary>
    public bool Contains(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && PrefixLength is >= 8 and < 32 && (ToUInt(address) & Mask) == (ToUInt(Address) & Mask);

    /// <summary>Plus c'est grand, mieux c'est : le câble avant le Wi-Fi, le Wi-Fi avant le reste.</summary>
    public static int Preference(LinkKind kind) => kind switch
    {
        LinkKind.Ethernet => 4,
        LinkKind.WiFi => 3,
        LinkKind.Loopback => 3,
        LinkKind.Unknown => 2,
        _ => 1,
    };

    private static uint ToUInt(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static IPAddress FromUInt(uint value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }
}

/// <summary>Les réseaux de ce PC, et où PC Switch écoute.</summary>
public interface INetworkView
{
    IReadOnlyList<LocalAdapter> Adapters();

    /// <summary>Adresse d'écoute pour les connexions entrantes.</summary>
    IPAddress ListenAddress { get; }
    int TcpPort { get; }
    int UdpPort { get; }
}

public static class NetworkViewExtensions
{
    /// <summary>Carte par laquelle cette adresse est joignable directement, ou null si elle est hors du réseau local.</summary>
    public static LocalAdapter? AdapterFor(this INetworkView view, IPAddress address) =>
        view.Adapters().Where(a => a.Contains(address)).OrderByDescending(a => LocalAdapter.Preference(a.Kind)).ThenByDescending(a => a.PrefixLength).FirstOrDefault();

    public static bool IsLocal(this INetworkView view, IPAddress address) => view.AdapterFor(address) is not null;
}

public sealed partial class WindowsNetworkView : INetworkView
{
    public const int DefaultTcpPort = 47810;
    public const int DefaultUdpPort = 47811;

    public IPAddress ListenAddress => IPAddress.Any;
    public int TcpPort => DefaultTcpPort;
    public int UdpPort => DefaultUdpPort;

    public IReadOnlyList<LocalAdapter> Adapters()
    {
        var found = new List<LocalAdapter>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    var properties = nic.GetIPProperties();
                    foreach (var unicast in properties.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        found.Add(new LocalAdapter(nic.Name, unicast.Address, unicast.PrefixLength, KindOf(nic, properties), nic.Speed));
                    }
                }
                catch (NetworkInformationException e)
                {
                    // La carte vient de disparaître (câble débranché) : elle sera revue au prochain passage.
                    Log.Write("Carte réseau " + nic.Name, e);
                }
            }
        }
        catch (NetworkInformationException e)
        {
            Log.Write("Lecture des cartes réseau", e);
        }
        return found;
    }

    private static LinkKind KindOf(NetworkInterface nic, IPInterfaceProperties properties)
    {
        const int bluetooth = 10, wirelessLan = 1, native80211 = 9;
        int index = properties.GetIPv4Properties()?.Index ?? 0;
        if (index != 0 && TryReadPhysical(index, out bool hardware, out int medium))
        {
            if (medium is wirelessLan or native80211) return LinkKind.WiFi;
            if (medium == bluetooth || !hardware) return LinkKind.Virtual;
        }
        return nic.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Wireless80211 => LinkKind.WiFi,
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => LinkKind.Ethernet,
            NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp => LinkKind.Virtual,
            _ => LinkKind.Unknown,
        };
    }

    /// <summary>Demande à Windows si la carte est un vrai composant et de quel type (structure MIB_IF_ROW2).</summary>
    private static unsafe bool TryReadPhysical(int interfaceIndex, out bool hardware, out int medium)
    {
        const int rowSize = 1352, indexOffset = 8, mediumOffset = 1140, flagsOffset = 1152;
        byte* row = stackalloc byte[rowSize];
        new Span<byte>(row, rowSize).Clear();
        *(int*)(row + indexOffset) = interfaceIndex;
        bool ok = GetIfEntry2(row) == 0;
        medium = ok ? *(int*)(row + mediumOffset) : 0;
        hardware = ok && (row[flagsOffset] & 1) != 0;
        return ok;
    }

    [LibraryImport("iphlpapi.dll")]
    private static unsafe partial int GetIfEntry2(byte* row);
}

/// <summary>Réseau réduit à ce PC : sert aux essais avec deux instances sur la même machine, sans rien exposer au réseau.</summary>
public sealed class LoopbackNetworkView(int tcpPort, int udpPort) : INetworkView
{
    public IPAddress ListenAddress => IPAddress.Loopback;
    public int TcpPort { get; } = tcpPort;
    public int UdpPort { get; } = udpPort;

    /// <summary>Ce que l'interface doit croire de la liaison (pour essayer les conseils Wi-Fi / câble).</summary>
    public LinkKind PretendKind { get; set; } = LinkKind.Loopback;

    public IReadOnlyList<LocalAdapter> Adapters() => [new LocalAdapter("Ce PC", IPAddress.Loopback, 8, PretendKind, 1_000_000_000)];
}
