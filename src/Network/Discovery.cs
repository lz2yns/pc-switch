using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using PcSwitch.Core;

namespace PcSwitch.Network;

public enum WaitingFor
{
    /// <summary>Le nouveau PC affiche un code et attend.</summary>
    Code = 0,

    /// <summary>Le nouveau PC est déjà associé et attend la reconnexion de son ancien PC.</summary>
    PairedPc = 1,
}

/// <summary>Une adresse du nouveau PC, telle qu'il l'annonce.</summary>
public sealed record AdvertisedAddress(string Ip, int Prefix, LinkKind Kind, long Speed);

/// <summary>
/// Réponse du nouveau PC à la recherche. Ce ne sont que des indications, que n'importe qui sur le réseau pourrait
/// falsifier : la confiance vient uniquement du code à 6 chiffres et de la connexion chiffrée.
/// </summary>
public sealed record Announcement(Guid Id, string Name, int Port, WaitingFor State, IReadOnlyList<AdvertisedAddress> Addresses);

/// <summary>Un chemin possible vers le nouveau PC : une carte d'ici et une adresse de là-bas, sur le même réseau.</summary>
public sealed record NetworkPath(LocalAdapter Local, IPAddress Remote, LinkKind RemoteKind, long RemoteSpeed)
{
    /// <summary>La liaison vaut ce que vaut son maillon le plus faible.</summary>
    public int Preference => Math.Min(LocalAdapter.Preference(Local.Kind), LocalAdapter.Preference(RemoteKind));

    public long Speed => Math.Min(Positive(Local.BitsPerSecond), Positive(RemoteSpeed));

    public LinkKind Kind => LocalAdapter.Preference(Local.Kind) <= LocalAdapter.Preference(RemoteKind) ? Local.Kind : RemoteKind;

    private static long Positive(long speed) => speed > 0 ? speed : 1;
}

public sealed record DiscoveredPc(Announcement Announcement, IReadOnlyList<NetworkPath> Paths);

internal static class DiscoveryProtocol
{
    private static ReadOnlySpan<byte> Question => "PCSWITCH1?"u8;
    private static ReadOnlySpan<byte> Answer => "PCSWITCH1!"u8;

    /// <summary>Tient dans un seul paquet réseau.</summary>
    public const int MaxPacket = 1400;

    public static byte[] MakeQuestion() => Question.ToArray();
    public static bool IsQuestion(ReadOnlySpan<byte> packet) => packet.SequenceEqual(Question);
    public static byte[] MakeAnswer(Announcement announcement) => [.. Answer, .. JsonSerializer.SerializeToUtf8Bytes(announcement)];

    public static Announcement? ReadAnswer(ReadOnlySpan<byte> packet)
    {
        if (!packet.StartsWith(Answer)) return null;
        try
        {
            var a = JsonSerializer.Deserialize<Announcement>(packet[Answer.Length..]);
            return a is { Name: not null, Addresses: not null, Port: > 0 and <= 65535 } && a.Addresses.All(x => x?.Ip is not null) ? a with { Name = PeerNames.Clean(a.Name) } : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static Socket Bind(IPAddress address, int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.EnableBroadcast = true;
            // Sans cela, un correspondant absent ferait échouer la réception suivante (particularité de Windows).
            const int connectionResetReporting = unchecked((int)0x9800000C);
            socket.IOControl(connectionResetReporting, [0, 0, 0, 0], null);
            socket.Bind(new IPEndPoint(address, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

public static class PeerNames
{
    /// <summary>Nom reçu du réseau, rendu inoffensif avant d'être affiché.</summary>
    public static string Clean(string? name)
    {
        string kept = new([.. (name ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c) && c is not ('\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))).Take(40)]);
        return string.IsNullOrWhiteSpace(kept) ? "PC sans nom" : kept.Trim();
    }
}

/// <summary>Base commune : une prise réseau par carte active, recréée quand les cartes changent (câble branché en cours de route).</summary>
public abstract class DiscoverySockets : IDisposable
{
    private readonly INetworkView _network;
    private readonly int _port;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<LocalAdapter, Socket> _sockets = new(new SameCard());
    private readonly ConcurrentDictionary<Socket, byte> _broken = new();
    private readonly SemaphoreSlim _wake = new(0);
    private volatile bool _rebuild;
    private Task? _loop;

    /// <summary>La vitesse d'un Wi-Fi change sans arrêt : ce n'est pas une autre carte pour autant.</summary>
    private sealed class SameCard : IEqualityComparer<LocalAdapter>
    {
        public bool Equals(LocalAdapter? a, LocalAdapter? b) => a is null || b is null ? a == b : a with { BitsPerSecond = 0 } == b with { BitsPerSecond = 0 };
        public int GetHashCode(LocalAdapter a) => a.Address.GetHashCode();
    }

    protected DiscoverySockets(INetworkView network, int port)
    {
        _network = network;
        _port = port;
    }

    protected INetworkView Network => _network;
    protected abstract void OnPacket(LocalAdapter adapter, Socket socket, ReadOnlySpan<byte> packet, IPEndPoint from);
    protected virtual void OnTick(IReadOnlyDictionary<LocalAdapter, Socket> sockets) { }

    public void Start()
    {
        NetworkChange.NetworkAddressChanged += OnAddressesChanged;
        _loop = Task.Run(LoopAsync);
    }

    private void OnAddressesChanged(object? sender, EventArgs e)
    {
        _rebuild = true;
        TryWake();
    }

    protected void TryWake()
    {
        try
        {
            _wake.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                Refresh();
                OnTick(_sockets);
            }
            catch (Exception e)
            {
                Log.Write("Recherche sur le réseau", e);
            }
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(2), _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        foreach (var socket in _sockets.Values) socket.Dispose();
        _sockets.Clear();
    }

    private void Refresh()
    {
        bool rebuild = _rebuild;
        _rebuild = false;
        var adapters = _network.Adapters().ToHashSet(new SameCard());
        foreach (var gone in _sockets.Where(s => rebuild || !adapters.Contains(s.Key) || _broken.ContainsKey(s.Value)).Select(s => s.Key).ToList())
        {
            _sockets[gone].Dispose();
            _sockets.Remove(gone);
        }
        _broken.Clear();
        foreach (var adapter in adapters)
        {
            if (_sockets.ContainsKey(adapter)) continue;
            try
            {
                var socket = DiscoveryProtocol.Bind(adapter.Address, _port);
                _sockets[adapter] = socket;
                _ = ReceiveAsync(adapter, socket);
            }
            catch (SocketException e)
            {
                Log.Write($"Écoute impossible sur {adapter.Name}", e);
            }
        }
    }

    private async Task ReceiveAsync(LocalAdapter adapter, Socket socket)
    {
        byte[] buffer = new byte[DiscoveryProtocol.MaxPacket];
        var anyone = new IPEndPoint(IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, anyone, _stop.Token).ConfigureAwait(false);
                var from = (IPEndPoint)received.RemoteEndPoint;
                if (adapter.Contains(from.Address)) OnPacket(adapter, socket, buffer.AsSpan(0, received.ReceivedBytes), from);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize)
            {
                // Paquet trop gros pour être l'un des nôtres.
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // Le réseau a lâché sous cette prise (Wi-Fi perdu, retour de veille) : elle est refaite au prochain passage,
                // sinon ce PC resterait sourd sur cette carte.
                _broken[socket] = 0;
                return;
            }
            catch (Exception e)
            {
                Log.Write("Paquet de recherche ignoré", e);
            }
        }
    }

    public virtual void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressesChanged;
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _loop?.Wait(TimeSpan.FromSeconds(3));
        GC.SuppressFinalize(this);
    }
}

/// <summary>Sur le nouveau PC : répond « je suis là » aux recherches venant du réseau local.</summary>
public sealed class DiscoveryResponder(INetworkView network, Func<Announcement?> describe) : DiscoverySockets(network, network.UdpPort)
{
    private const int MaxAnswersPerSecond = 40;
    private readonly Lock _gate = new();
    private long _second;
    private int _answers;

    protected override void OnPacket(LocalAdapter adapter, Socket socket, ReadOnlySpan<byte> packet, IPEndPoint from)
    {
        if (!DiscoveryProtocol.IsQuestion(packet) || !TakeSlot() || describe() is not { } announcement) return;
        byte[] answer = DiscoveryProtocol.MakeAnswer(announcement);
        if (answer.Length <= DiscoveryProtocol.MaxPacket) socket.SendTo(answer, from);
    }

    private bool TakeSlot()
    {
        lock (_gate)
        {
            long second = Environment.TickCount64 / 1000;
            if (second != _second) (_second, _answers) = (second, 0);
            return ++_answers <= MaxAnswersPerSecond;
        }
    }
}

/// <summary>Sur l'ancien PC : cherche le nouveau sur toutes les cartes réseau actives, toutes les deux secondes.</summary>
public sealed class DiscoveryClient(INetworkView network) : DiscoverySockets(network, 0)
{
    private const int ForgetAfterMs = 9000;

    /// <summary>Au-delà, un réseau est trop grand pour être parcouru adresse par adresse : on s'en tient aux plus proches de la nôtre.</summary>
    private const int NeighbourPrefix = 24;

    private sealed record Sighting(Announcement Announcement, LocalAdapter Local, IPAddress From, long Seen);

    private readonly ConcurrentDictionary<(Guid, IPAddress, IPAddress), Sighting> _sightings = new();
    private readonly ConcurrentDictionary<IPAddress, byte> _manual = new();
    private string _lastSignature = "";
    private volatile bool _askEveryone;

    /// <summary>La liste des PC trouvés a changé.</summary>
    public event Action? Changed;

    /// <summary>Interroge aussi cette adresse directement (saisie à la main).</summary>
    public void AskDirectly(IPAddress address)
    {
        _manual[address] = 0;
        TryWake();
    }

    /// <summary>
    /// Interroge une fois toutes les adresses voisines, une par une. Certaines box ne transmettent pas les appels adressés
    /// à tout le monde : c'est alors la seule façon de retrouver un PC qui a changé d'adresse.
    /// </summary>
    public void AskEveryone()
    {
        _askEveryone = true;
        TryWake();
    }

    private static IEnumerable<IPAddress> Neighbours(LocalAdapter adapter)
    {
        // Sur un câble direct, tout le monde s'entend ; une carte virtuelle ne mène pas à l'autre PC.
        if (adapter.IsSelfAssigned || adapter.Kind == LinkKind.Virtual || adapter.PrefixLength is < 8 or > 30) return [];
        return (adapter with { PrefixLength = Math.Max(adapter.PrefixLength, NeighbourPrefix) }).Others();
    }

    protected override void OnTick(IReadOnlyDictionary<LocalAdapter, Socket> sockets)
    {
        byte[] question = DiscoveryProtocol.MakeQuestion();
        bool everyone = _askEveryone;
        _askEveryone = false;
        foreach (var (adapter, socket) in sockets)
        {
            var targets = new HashSet<IPAddress> { adapter.Broadcast };
            if (adapter.Kind != LinkKind.Loopback && !IPAddress.IsLoopback(adapter.Address)) targets.Add(IPAddress.Broadcast);
            else targets.Add(adapter.Address);
            foreach (var manual in _manual.Keys) if (adapter.Contains(manual)) targets.Add(manual);
            if (everyone) targets.UnionWith(Neighbours(adapter));
            foreach (var target in targets)
            {
                try
                {
                    socket.SendTo(question, new IPEndPoint(target, Network.UdpPort));
                }
                catch (SocketException)
                {
                    // Carte en cours de connexion ou de déconnexion : nouvel essai dans deux secondes.
                }
            }
        }
        long now = Environment.TickCount64;
        foreach (var (key, sighting) in _sightings)
            if (now - sighting.Seen > ForgetAfterMs) _sightings.TryRemove(key, out _);
        NotifyIfChanged();
    }

    protected override void OnPacket(LocalAdapter adapter, Socket socket, ReadOnlySpan<byte> packet, IPEndPoint from)
    {
        if (from.Port != Network.UdpPort || DiscoveryProtocol.ReadAnswer(packet) is not { } announcement) return;
        if (_sightings.Count > 200) return;
        _sightings[(announcement.Id, adapter.Address, from.Address)] = new Sighting(announcement, adapter, from.Address, Environment.TickCount64);
        NotifyIfChanged();
    }

    private void NotifyIfChanged()
    {
        string signature = string.Join('|', Found.Select(p => $"{p.Announcement.Id}{p.Announcement.Name}{p.Announcement.State}{string.Join(',', p.Paths.Select(x => x.Local.Address + ">" + x.Remote))}"));
        if (Interlocked.Exchange(ref _lastSignature, signature) != signature) Changed?.Invoke();
    }

    /// <summary>PC trouvés, chacun avec ses chemins possibles, du meilleur (câble) au moins bon.</summary>
    public IReadOnlyList<DiscoveredPc> Found =>
        [.. _sightings.Values.GroupBy(s => s.Announcement.Id).Select(group =>
        {
            var latest = group.MaxBy(s => s.Seen)!.Announcement;
            return new DiscoveredPc(latest, Paths.Combine(Network, latest, [.. group.Select(s => (s.Local, s.From))]));
        }).OrderBy(p => p.Announcement.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Announcement.Id)];
}

public static class Paths
{
    /// <summary>
    /// Tous les chemins vers un PC : ceux par lesquels il a répondu, et ceux que ses adresses annoncées rendent possibles.
    /// </summary>
    internal static IReadOnlyList<NetworkPath> Combine(INetworkView network, Announcement pc, IReadOnlyList<(LocalAdapter Local, IPAddress From)> seen)
    {
        var paths = new Dictionary<(IPAddress, IPAddress), NetworkPath>();
        var announced = pc.Addresses.Select(a => (Info: a, Ip: IPAddress.TryParse(a.Ip, out var ip) ? ip : null)).Where(a => a.Ip is not null).ToList();
        foreach (var (local, from) in seen)
        {
            var info = announced.FirstOrDefault(a => a.Ip!.Equals(from)).Info;
            paths[(local.Address, from)] = new NetworkPath(local, from, info?.Kind ?? LinkKind.Unknown, info?.Speed ?? 0);
        }
        foreach (var (info, ip) in announced)
            foreach (var local in network.Adapters().Where(a => a.Contains(ip!)))
                paths.TryAdd((local.Address, ip!), new NetworkPath(local, ip!, info.Kind, info.Speed));
        return Order(paths.Values);
    }

    public static IReadOnlyList<NetworkPath> Order(IEnumerable<NetworkPath> paths) =>
        [.. paths.OrderByDescending(p => p.Preference).ThenByDescending(p => p.Speed).ThenBy(p => p.Remote.ToString(), StringComparer.Ordinal)];
}
