using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using PcSwitch.Core;

namespace PcSwitch.Network;

public enum ConnectionKind : byte
{
    Pairing = 1,

    /// <summary>Messages entre les deux applications (choix, progression, pause…).</summary>
    Control = 2,

    /// <summary>Contenu des fichiers.</summary>
    Data = 3,
}

/// <summary>Une connexion chiffrée et authentifiée avec l'autre PC.</summary>
public sealed record PeerConnection(SecureStream Stream, ConnectionKind Kind, NetworkPath Path) : IDisposable
{
    public NetworkPath Path { get; private set; } = Path;

    /// <summary>
    /// Adresse tapée à la main ou retrouvée après un redémarrage : c'est l'autre PC qui dit par quelle carte il répond.
    /// Rend vrai si cela nous apprend quelque chose.
    /// </summary>
    public bool Learn(LinkKind remoteKind, long remoteSpeed)
    {
        if (Path.RemoteKind != LinkKind.Unknown || remoteKind == LinkKind.Unknown) return false;
        Path = Path with { RemoteKind = remoteKind, RemoteSpeed = remoteSpeed };
        return true;
    }

    public void Dispose() => Stream.Dispose();
}

/// <summary>Premier message d'une connexion : à quoi elle sert et pour quel transfert.</summary>
internal static class Greeting
{
    /// <summary>À augmenter à chaque changement incompatible des échanges.</summary>
    public const ushort Protocol = 1;

    private const int Size = 19;

    public static void Send(Stream stream, ConnectionKind kind, Guid sessionId)
    {
        byte[] message = new byte[Size];
        message[0] = (byte)kind;
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(1), Protocol);
        sessionId.TryWriteBytes(message.AsSpan(3));
        stream.Write(message, 0, message.Length);
    }

    public static (ConnectionKind Kind, ushort Protocol, Guid SessionId) Read(Stream stream)
    {
        byte[] message = new byte[Size];
        stream.ReadExactly(message);
        return ((ConnectionKind)message[0], BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(1)), new Guid(message.AsSpan(3)));
    }
}

/// <summary>Sur l'ancien PC : ouvre les connexions vers le nouveau. C'est toujours l'ancien PC qui appelle.</summary>
public static class OldPcConnector
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Temps laissé à la personne devant le nouveau PC pour cliquer sur « Accepter ».</summary>
    public static readonly TimeSpan AcceptancePatience = TimeSpan.FromMinutes(10);

    /// <summary>S'associe avec le code tapé par l'utilisateur. Bloquant.</summary>
    /// <param name="waitingForAcceptance">Le code est bon : il reste à accepter sur le nouveau PC.</param>
    public static (PairingResult Result, NetworkPath Path) Pair(IReadOnlyList<NetworkPath> paths, int port, Identity me, string code, string myName,
        Action<string>? waitingForAcceptance, CancellationToken ct)
    {
        using var connection = Open(paths, port, me, null, ConnectionKind.Pairing, Guid.Empty, ct);
        var proven = PairingProtocol.RunAsOldPc(connection.Stream, me, connection.Stream.PeerFingerprint, code, myName, ct);
        waitingForAcceptance?.Invoke(proven.PeerName);
        return (PairingProtocol.WaitForAcceptance(connection.Stream, proven, AcceptancePatience, ct), connection.Path);
    }

    /// <summary>Ouvre une connexion par le premier chemin qui répond (le meilleur d'abord).</summary>
    public static PeerConnection Open(IReadOnlyList<NetworkPath> paths, int port, Identity me, byte[]? expectedPeer, ConnectionKind kind, Guid sessionId, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var path in paths)
        {
            Socket? socket = null;
            try
            {
                socket = ConnectTcp(path, port, ct);
                using var cancel = ct.Register(socket.Dispose);
                var stream = SecureStream.Connect(socket, me, expectedPeer, HandshakeTimeout);
                Greeting.Send(stream, kind, sessionId);
                return new PeerConnection(stream, kind, path);
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                socket?.Dispose();
                ct.ThrowIfCancellationRequested();
                Log.WriteRepeated($"Connexion par {path.Local.Name} vers {path.Remote}:{port}", e);
                last = e;
            }
        }
        throw new PairingException(PairingFailure.ConnectionLost, inner: last);
    }

    private static Socket ConnectTcp(NetworkPath path, int port, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            // Partir de la bonne carte : si les deux PC ont à la fois le câble et le Wi-Fi, c'est le câble qui sert.
            socket.Bind(new IPEndPoint(path.Local.Address, 0));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ConnectTimeout);
            socket.ConnectAsync(new IPEndPoint(path.Remote, port), limit.Token).AsTask().GetAwaiter().GetResult();
            SocketTuning.Apply(socket);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

internal static class SocketTuning
{
    public static void Apply(Socket socket)
    {
        socket.NoDelay = true;
        // Détecte un PC éteint ou débranché même quand plus rien ne circule. Windows ne doit pas abandonner avant nous :
        // c'est la liaison (SessionTimings.SilenceLimit) qui décide qu'un silence est une coupure.
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 6);
        // Sans ce réglage, un envoi resté sans réponse une vingtaine de secondes coupe la connexion.
        const int tcpProtocol = 6, maxRetransmissionSeconds = 5;
        socket.SetRawSocketOption(tcpProtocol, maxRetransmissionSeconds, BitConverter.GetBytes(45));
    }
}

/// <summary>Un ancien PC a prouvé qu'il connaît le code : il reste à accepter ou refuser, sur l'écran du nouveau PC.</summary>
public sealed class PairingRequest
{
    private readonly NewPcListener _listener;
    private readonly SecureStream _stream;
    private readonly PairingResult _result;
    private int _answered;

    internal PairingRequest(NewPcListener listener, SecureStream stream, PairingResult result, NetworkPath path)
    {
        _listener = listener;
        _stream = stream;
        _result = result;
        Path = path;
    }

    public string PeerName => _result.PeerName;
    public NetworkPath Path { get; }

    /// <summary>Ce que donnera l'association si elle est acceptée.</summary>
    internal PairingResult Result => _result;

    /// <summary>L'ancien PC est parti sans attendre la réponse.</summary>
    public event Action? Withdrawn;

    public bool IsAnswered => Volatile.Read(ref _answered) != 0;

    /// <summary>Accepte : à partir de maintenant, seul cet ancien PC peut se connecter.</summary>
    public PairingResult? Accept()
    {
        if (Interlocked.Exchange(ref _answered, 1) != 0) return null;
        _listener.Trust(_result.SessionId, _result.PeerFingerprint);
        try
        {
            PairingProtocol.Accept(_stream, _result.SessionId);
            return _result;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            _listener.Forget();
            return null;
        }
    }

    public void Refuse()
    {
        if (Interlocked.Exchange(ref _answered, 1) != 0) return;
        PairingProtocol.Refuse(_stream, PairingFailure.RefusedByUser, TimeSpan.Zero);
    }

    /// <summary>Attend que l'ancien PC ferme la connexion (réponse reçue, ou abandon).</summary>
    internal void WaitForEnd()
    {
        try
        {
            _stream.ReadByte();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
        if (Interlocked.Exchange(ref _answered, 1) == 0) Withdrawn?.Invoke();
    }
}

/// <summary>
/// Sur le nouveau PC : attend les connexions. Avant l'association, seule une demande d'association est possible ;
/// après, seul l'ancien PC associé peut entrer.
/// </summary>
public sealed class NewPcListener : IDisposable
{
    private const int MaxStrangers = 12;
    private const int PortsToTry = 10;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    private readonly INetworkView _network;
    private readonly Identity _me;
    private readonly PairingDesk _desk;
    private readonly string _name;
    private readonly Socket _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _strangers = new(MaxStrangers);
    private int _pairing;
    private volatile Peer? _peer;

    private sealed record Peer(Guid SessionId, byte[] Fingerprint);

    public NewPcListener(INetworkView network, Identity me, PairingDesk desk, string name)
    {
        _network = network;
        _me = me;
        _desk = desk;
        _name = name;
        (_listener, Port) = Listen(network);
    }

    /// <summary>Port réellement utilisé, annoncé par la découverte.</summary>
    public int Port { get; }

    public event Action<PairingRequest>? PairingRequested;
    public event Action<PeerConnection>? Connected;

    /// <summary>Un essai a échoué (mauvais code…).</summary>
    public event Action<PairingFailure>? PairingFailed;

    public bool IsPaired => _peer is not null;

    /// <summary>Ports possibles, dans l'ordre : les suivants servent si un autre programme occupe le premier (celui de la découverte est sauté).</summary>
    internal static IReadOnlyList<int> PossiblePorts(int tcpPort) => tcpPort == 0 ? [] : [tcpPort, .. Enumerable.Range(tcpPort + 2, PortsToTry - 1)];

    private static (Socket, int) Listen(INetworkView network)
    {
        SocketException? last = null;
        foreach (int port in network.TcpPort == 0 ? [0] : PossiblePorts(network.TcpPort))
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
            try
            {
                socket.Bind(new IPEndPoint(network.ListenAddress, port));
                socket.Listen(32);
                return (socket, ((IPEndPoint)socket.LocalEndPoint!).Port);
            }
            catch (SocketException e)
            {
                last = e;
                socket.Dispose();
            }
        }
        throw new IOException("Aucun port réseau disponible.", last);
    }

    /// <summary>Ports à autoriser dans le pare-feu.</summary>
    public static string FirewallPorts(int tcpPort) => $"{tcpPort},{tcpPort + 2}-{tcpPort + PortsToTry}";

    public void Start() => new Thread(AcceptLoop) { IsBackground = true, Name = "PC Switch - accueil" }.Start();

    /// <summary>N'accepte plus que ce PC, pour ce transfert.</summary>
    public void Trust(Guid sessionId, byte[] fingerprint) => _peer = new Peer(sessionId, fingerprint);

    public void Forget() => _peer = null;

    private void AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = _listener.Accept();
            }
            catch (SocketException e) when (!_stop.IsCancellationRequested)
            {
                Log.Write("Accueil d'une connexion", e);
                Thread.Sleep(100);
                continue;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                return;
            }
            // Au-delà d'un petit nombre de connexions non identifiées en même temps, on raccroche.
            if (!_strangers.Wait(0))
            {
                socket.Dispose();
                continue;
            }
            new Thread(() => Welcome(socket)) { IsBackground = true, Name = "PC Switch - connexion entrante" }.Start();
        }
    }

    private void Welcome(Socket socket)
    {
        bool counted = true;
        void Identified()
        {
            if (counted) _strangers.Release();
            counted = false;
        }

        try
        {
            using var stop = _stop.Token.Register(socket.Dispose);
            var remote = ((IPEndPoint)socket.RemoteEndPoint!).Address;
            var local = _network.Adapters().FirstOrDefault(a => a.Address.Equals(((IPEndPoint)socket.LocalEndPoint!).Address)) ?? _network.AdapterFor(remote);
            if (local is null || !local.Contains(remote))
            {
                // Jamais de connexion venant d'ailleurs que du réseau local, même si le pare-feu la laissait passer.
                Log.Write($"Connexion refusée, hors du réseau local : {remote}");
                socket.Dispose();
                return;
            }
            SocketTuning.Apply(socket);
            var stream = SecureStream.Accept(socket, _me, IsAllowed, HandshakeTimeout);
            var (kind, protocol, sessionId) = ReadGreeting(stream);
            var path = new NetworkPath(local, remote, LinkKind.Unknown, 0);

            if (kind == ConnectionKind.Pairing)
            {
                HandlePairing(stream, protocol, path, Identified);
                return;
            }
            var peer = _peer;
            if (peer is null || protocol != Greeting.Protocol || sessionId != peer.SessionId || !CryptographicOperations.FixedTimeEquals(stream.PeerFingerprint, peer.Fingerprint)
                || kind is not (ConnectionKind.Control or ConnectionKind.Data) || Connected is null)
            {
                stream.Dispose();
                return;
            }
            Identified();
            Connected.Invoke(new PeerConnection(stream, kind, path));
        }
        catch (Exception e)
        {
            // Quelle que soit la raison, une connexion ratée ne doit pas arrêter l'application : l'ancien PC rappellera.
            Log.Write("Connexion entrante abandonnée", e);
            socket.Dispose();
        }
        finally
        {
            if (counted) _strangers.Release();
        }
    }

    private static (ConnectionKind, ushort, Guid) ReadGreeting(SecureStream stream)
    {
        using var limit = new Timer(_ => stream.Dispose(), null, HandshakeTimeout, Timeout.InfiniteTimeSpan);
        return Greeting.Read(stream);
    }

    private bool IsAllowed(byte[] fingerprint) => _peer is not { } peer || CryptographicOperations.FixedTimeEquals(fingerprint, peer.Fingerprint);

    private void HandlePairing(SecureStream stream, ushort protocol, NetworkPath path, Action identified)
    {
        using (stream)
        {
            if (protocol != Greeting.Protocol)
            {
                PairingProtocol.Refuse(stream, PairingFailure.VersionMismatch, TimeSpan.Zero);
                PairingFailed?.Invoke(PairingFailure.VersionMismatch);
                Linger(stream);
                return;
            }
            // Une seule association à la fois, réponse de l'utilisateur comprise.
            if (_peer is not null || Interlocked.CompareExchange(ref _pairing, 1, 0) != 0)
            {
                PairingProtocol.Refuse(stream, PairingFailure.Busy, TimeSpan.Zero);
                Linger(stream);
                return;
            }
            try
            {
                var result = PairingProtocol.ProveAsNewPc(stream, _me, stream.PeerFingerprint, _desk, _name);
                identified();
                var request = new PairingRequest(this, stream, result, path);
                PairingRequested?.Invoke(request);
                request.WaitForEnd();
            }
            catch (PairingException e)
            {
                PairingFailed?.Invoke(e.Failure);
                Linger(stream);
            }
            finally
            {
                Volatile.Write(ref _pairing, 0);
            }
        }
    }

    /// <summary>Laisse à l'autre PC le temps de lire le refus avant de raccrocher.</summary>
    private static void Linger(SecureStream stream)
    {
        using var limit = new Timer(_ => stream.Dispose(), null, TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
        try
        {
            while (stream.ReadByte() >= 0) { }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _listener.Dispose();
    }
}
