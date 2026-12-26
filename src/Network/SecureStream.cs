using System.Net.Sockets;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using CryptographicOperations = System.Security.Cryptography.CryptographicOperations;

namespace PcSwitch.Network;

/// <summary>L'autre PC n'est pas celui attendu, ou la connexion chiffrée n'a pas pu s'établir.</summary>
public sealed class SecureConnectionException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// Connexion chiffrée en TLS 1.3 uniquement, où chacun présente son certificat temporaire.
/// Un fil peut lire pendant qu'un autre écrit. Fermer le flux coupe la connexion immédiatement.
/// </summary>
public sealed class SecureStream : Stream
{
    private readonly Socket _socket;
    private readonly SocketStream _network;
    private readonly TlsProtocol _protocol;
    private int _closed;

    private SecureStream(Socket socket, SocketStream network, TlsProtocol protocol, byte[] peerFingerprint)
    {
        _socket = socket;
        _network = network;
        _protocol = protocol;
        PeerFingerprint = peerFingerprint;
    }

    /// <summary>Empreinte du certificat présenté par l'autre PC (dont il a prouvé posséder la clé).</summary>
    public byte[] PeerFingerprint { get; }

    public bool IsOpen => Volatile.Read(ref _closed) == 0;

    /// <summary>Moment où l'autre PC a envoyé quelque chose pour la dernière fois (même échelle que <see cref="Environment.TickCount64"/>).</summary>
    public long LastReceived => _network.LastReceived;

    /// <summary>Annonce qu'il n'y aura plus d'envoi, sans perdre ce qui est déjà parti.</summary>
    public void EndOfSending()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Établit la connexion chiffrée côté demandeur (ancien PC).</summary>
    /// <param name="expectedPeer">Empreinte exigée, ou null pendant l'association (le code la confirmera).</param>
    public static SecureStream Connect(Socket socket, Identity me, byte[]? expectedPeer, TimeSpan timeout) =>
        Establish(socket, timeout, raw =>
        {
            var client = new Client(me, expectedPeer);
            var protocol = new TlsClientProtocol(raw);
            protocol.Connect(client);
            return (protocol, client.PeerFingerprint);
        });

    /// <summary>Établit la connexion chiffrée côté accueil (nouveau PC).</summary>
    /// <param name="isAllowed">Décide si l'empreinte présentée est acceptable.</param>
    public static SecureStream Accept(Socket socket, Identity me, Func<byte[], bool> isAllowed, TimeSpan timeout) =>
        Establish(socket, timeout, raw =>
        {
            var server = new Server(me, isAllowed);
            var protocol = new TlsServerProtocol(raw);
            protocol.Accept(server);
            return (protocol, server.PeerFingerprint);
        });

    private static SecureStream Establish(Socket socket, TimeSpan timeout, Func<Stream, (TlsProtocol, byte[]?)> handshake)
    {
        // Délai global : un correspondant qui n'envoie presque rien ne doit pas occuper la place indéfiniment.
        using var deadline = new Timer(_ => socket.Dispose(), null, timeout, Timeout.InfiniteTimeSpan);
        try
        {
            socket.NoDelay = true;
            var network = new SocketStream(socket);
            var (protocol, peer) = handshake(network);
            if (peer is null) throw new SecureConnectionException("L'autre PC n'a pas présenté de certificat.");
            if (!deadline.Change(Timeout.Infinite, Timeout.Infinite)) throw new SecureConnectionException("Délai dépassé.");
            return new SecureStream(socket, network, protocol, peer);
        }
        catch (Exception e)
        {
            socket.Dispose();
            if (e is SecureConnectionException) throw;
            throw new SecureConnectionException("Connexion chiffrée impossible : " + e.Message, e);
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => count == 0 ? 0 : _protocol.ReadApplicationData(buffer, offset, count);

    /// <summary>Un seul fil écrit à la fois. Les enregistrements TLS d'un même envoi partent groupés.</summary>
    public override void Write(byte[] buffer, int offset, int count)
    {
        _network.Hold();
        try
        {
            _protocol.WriteApplicationData(buffer, offset, count);
        }
        finally
        {
            _network.Release();
        }
    }

    public override void Flush() { }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _closed, 1) == 0) _socket.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>
    /// Accès au réseau : regroupe lectures et envois (un appel système pour plusieurs enregistrements TLS) et
    /// traduit les erreurs de socket en erreurs d'entrée-sortie ordinaires.
    /// </summary>
    private sealed class SocketStream(Socket socket) : Stream
    {
        private readonly byte[] _in = GC.AllocateUninitializedArray<byte>(256 * 1024);
        private readonly byte[] _out = GC.AllocateUninitializedArray<byte>(256 * 1024);
        private readonly Lock _outGate = new();
        private int _inStart, _inEnd, _outLength;
        private bool _held;
        private long _lastReceived = Environment.TickCount64;

        public long LastReceived => Interlocked.Read(ref _lastReceived);

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> target)
        {
            if (_inStart == _inEnd)
            {
                _inStart = _inEnd = 0;
                try
                {
                    _inEnd = socket.Receive(_in);
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException)
                {
                    throw Cut(e);
                }
                if (_inEnd == 0) return 0;
                Interlocked.Exchange(ref _lastReceived, Environment.TickCount64);
            }
            int n = Math.Min(target.Length, _inEnd - _inStart);
            _in.AsSpan(_inStart, n).CopyTo(target);
            _inStart += n;
            return n;
        }

        /// <summary>Retient les envois jusqu'à <see cref="Release"/>, pour les grouper.</summary>
        public void Hold()
        {
            lock (_outGate) _held = true;
        }

        public void Release()
        {
            lock (_outGate)
            {
                _held = false;
                SendPending();
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_outGate)
            {
                if (_outLength + count > _out.Length) SendPending();
                if (count > _out.Length)
                {
                    Send(buffer.AsSpan(offset, count));
                    return;
                }
                buffer.AsSpan(offset, count).CopyTo(_out.AsSpan(_outLength));
                _outLength += count;
                if (!_held) SendPending();
            }
        }

        private void SendPending()
        {
            int length = _outLength;
            _outLength = 0;
            if (length > 0) Send(_out.AsSpan(0, length));
        }

        private void Send(ReadOnlySpan<byte> data)
        {
            try
            {
                while (!data.IsEmpty) data = data[socket.Send(data)..];
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                throw Cut(e);
            }
        }

        private static IOException Cut(Exception e) => new("Connexion réseau coupée.", e);

        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static readonly int[] CipherSuites =
        [CipherSuite.TLS_AES_256_GCM_SHA384, CipherSuite.TLS_AES_128_GCM_SHA256, CipherSuite.TLS_CHACHA20_POLY1305_SHA256];

    private static readonly SignatureAndHashAlgorithm Signature =
        SignatureAndHashAlgorithm.GetInstance(HashAlgorithm.sha256, SignatureAlgorithm.ecdsa);

    private static TlsCredentials Credentials(TlsContext context, BcTlsCrypto crypto, Identity me)
    {
        var certificate = new Certificate(TlsUtilities.EmptyBytes, [new CertificateEntry(crypto.CreateCertificate(CertificateType.X509, me.Certificate), null)]);
        return new BcDefaultTlsCredentialedSigner(new TlsCryptoParameters(context), crypto, PrivateKeyFactory.CreateKey(me.PrivateKey), certificate, Signature);
    }

    /// <summary>Empreinte du certificat reçu. Un seul certificat est admis : il n'y a pas d'autorité, donc pas de chaîne.</summary>
    private static byte[] FingerprintOf(Certificate? certificate)
    {
        if (certificate is null || certificate.IsEmpty || certificate.Length != 1) throw new TlsFatalAlert(AlertDescription.bad_certificate);
        return Identity.FingerprintOf(certificate.GetCertificateAt(0).GetEncoded());
    }

    private sealed class Client(Identity me, byte[]? expectedPeer) : DefaultTlsClient(new WindowsAesTlsCrypto()), TlsAuthentication
    {
        public byte[]? PeerFingerprint { get; private set; }

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv13.Only();
        protected override int[] GetSupportedCipherSuites() => CipherSuites;
        protected override IList<SignatureAndHashAlgorithm> GetSupportedSignatureAlgorithms() => [Signature];
        public override TlsAuthentication GetAuthentication() => this;

        public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
        {
            byte[] fingerprint = FingerprintOf(serverCertificate.Certificate);
            if (expectedPeer is not null && !CryptographicOperations.FixedTimeEquals(fingerprint, expectedPeer))
                throw new TlsFatalAlert(AlertDescription.certificate_unknown);
            PeerFingerprint = fingerprint;
        }

        public TlsCredentials GetClientCredentials(CertificateRequest certificateRequest) => Credentials(m_context, (BcTlsCrypto)Crypto, me);
    }

    private sealed class Server(Identity me, Func<byte[], bool> isAllowed) : DefaultTlsServer(new WindowsAesTlsCrypto())
    {
        public byte[]? PeerFingerprint { get; private set; }

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv13.Only();
        protected override int[] GetSupportedCipherSuites() => CipherSuites;
        public override TlsCredentials GetCredentials() => Credentials(m_context, (BcTlsCrypto)Crypto, me);
        public override CertificateRequest GetCertificateRequest() => new(TlsUtilities.EmptyBytes, [Signature], null, null);

        public override void NotifyClientCertificate(Certificate clientCertificate)
        {
            byte[] fingerprint = FingerprintOf(clientCertificate);
            if (!isAllowed(fingerprint)) throw new TlsFatalAlert(AlertDescription.certificate_unknown);
            PeerFingerprint = fingerprint;
        }
    }

}
