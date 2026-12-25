using System.Buffers.Binary;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Agreement.JPake;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace PcSwitch.Network;

public enum PairingFailure
{
    /// <summary>Code incorrect (ou quelqu'un s'est glissé entre les deux PC : le résultat est le même, on refuse).</summary>
    WrongCode,
    Busy,
    TooManyFailures,
    RefusedByUser,
    VersionMismatch,
    ConnectionLost,
}

public sealed class PairingException(PairingFailure failure, TimeSpan retryAfter = default, Exception? inner = null) : Exception(failure.ToString(), inner)
{
    public PairingFailure Failure { get; } = failure;
    public TimeSpan RetryAfter { get; } = retryAfter;
}

/// <summary>Résultat d'une association réussie, identique des deux côtés.</summary>
public sealed record PairingResult(Guid SessionId, string PeerName, byte[] PeerFingerprint);

/// <summary>
/// Association par le code à 6 chiffres, avec le protocole J-PAKE de BouncyCastle (RFC 8236) à l'intérieur de la
/// connexion TLS. Le code ne circule jamais, même chiffré, et l'écoute de l'échange ne permet pas de le retrouver.
/// <para>
/// Chaque PC entre dans J-PAKE sous un nom contenant l'empreinte de son certificat, et attend de l'autre un nom contenant
/// l'empreinte <i>réellement vue</i> sur la connexion. Un intermédiaire présenterait forcément un autre certificat :
/// les deux calculs divergeraient et l'association échouerait.
/// </para>
/// </summary>
internal static class PairingProtocol
{
    private const int MaxMessage = 8 * 1024;
    private static readonly TimeSpan ExchangeTimeout = TimeSpan.FromSeconds(20);

    private enum Step : byte { Round1 = 1, Round2 = 2, Round3 = 3, Accepted = 4, Refused = 5 }

    private static string OldPcId(byte[] fingerprint) => "PCSwitch/v1|ancien|" + Convert.ToHexStringLower(fingerprint);
    private static string NewPcId(byte[] fingerprint) => "PCSwitch/v1|nouveau|" + Convert.ToHexStringLower(fingerprint);

    private static JPakeParticipant Participant(string id, string code) =>
        new(id, code.ToCharArray(), JPakePrimeOrderGroups.NIST_3072, new Sha256Digest(), new SecureRandom());

    /// <summary>Côté ancien PC : l'utilisateur vient de taper le code. L'association n'est valable qu'après l'accord du nouveau PC.</summary>
    public static PairingResult RunAsOldPc(Stream stream, Identity me, byte[] peerFingerprint, string code, string myName, CancellationToken ct)
    {
        using var cancel = ct.Register(stream.Dispose);
        string myId = OldPcId(me.Fingerprint), peerId = NewPcId(peerFingerprint);
        var participant = Participant(myId, code);
        try
        {
            using (new Deadline(stream, ExchangeTimeout))
            {
                Send(stream, Step.Round1, [Encoding.UTF8.GetBytes(myName), .. Pack(participant.CreateRound1PayloadToSend())]);
                var first = Receive(stream, Step.Round1, 7);
                participant.ValidateRound1PayloadReceived(UnpackRound1(peerId, first));
                string peerName = PeerNames.Clean(Encoding.UTF8.GetString(first[0]));
                Send(stream, Step.Round2, Pack(participant.CreateRound2PayloadToSend()));
                participant.ValidateRound2PayloadReceived(UnpackRound2(peerId, Receive(stream, Step.Round2, 3)));
                var key = participant.CalculateKeyingMaterial();
                // L'ancien PC prouve le premier qu'il connaît le code ; le nouveau ne répond que si la preuve est bonne.
                Send(stream, Step.Round3, [participant.CreateRound3PayloadToSend(key).MacTag.ToByteArray()]);
                participant.ValidateRound3PayloadReceived(new JPakeRound3Payload(peerId, SignedNumber(Receive(stream, Step.Round3, 1)[0])), key);
                return new PairingResult(Guid.Empty, peerName, peerFingerprint);
            }
        }
        catch (Exception e) when (IsProofFailure(e))
        {
            throw new PairingException(PairingFailure.WrongCode, inner: e);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            throw new PairingException(PairingFailure.ConnectionLost, inner: e);
        }
    }

    /// <summary>Les calculs de J-PAKE ne concordent pas, ou l'autre a envoyé des nombres invalides.</summary>
    private static bool IsProofFailure(Exception e) => e is CryptoException or ArgumentException or ArithmeticException or InvalidOperationException;

    /// <summary>Attend que la personne devant le nouveau PC clique sur « Accepter ».</summary>
    public static PairingResult WaitForAcceptance(Stream stream, PairingResult proven, TimeSpan patience, CancellationToken ct)
    {
        using var cancel = ct.Register(stream.Dispose);
        try
        {
            using (new Deadline(stream, patience))
                return proven with { SessionId = new Guid(Receive(stream, Step.Accepted, 1)[0]) };
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or ArgumentException)
        {
            ct.ThrowIfCancellationRequested();
            throw new PairingException(PairingFailure.ConnectionLost, inner: e);
        }
    }

    /// <summary>Côté nouveau PC : vérifie que l'autre connaît le code affiché. N'accepte encore rien.</summary>
    public static PairingResult ProveAsNewPc(Stream stream, Identity me, byte[] peerFingerprint, PairingDesk desk, string myName)
    {
        var refusal = desk.TryBegin(out string code, out var wait);
        if (refusal != PairingRefusal.None)
        {
            var failure = refusal == PairingRefusal.Busy ? PairingFailure.Busy : PairingFailure.TooManyFailures;
            Refuse(stream, failure, wait);
            throw new PairingException(failure, wait);
        }

        bool success = false;
        try
        {
            string myId = NewPcId(me.Fingerprint), peerId = OldPcId(peerFingerprint);
            var participant = Participant(myId, code);
            using (new Deadline(stream, ExchangeTimeout))
            {
                // BouncyCastle veut que chaque tour soit préparé avant de vérifier celui de l'autre. Préparer n'est pas envoyer :
                // rien ne part vers l'ancien PC avant que son message du même tour ait été contrôlé.
                byte[][] round1 = Pack(participant.CreateRound1PayloadToSend());
                var first = Receive(stream, Step.Round1, 7);
                participant.ValidateRound1PayloadReceived(UnpackRound1(peerId, first));
                string peerName = PeerNames.Clean(Encoding.UTF8.GetString(first[0]));
                Send(stream, Step.Round1, [Encoding.UTF8.GetBytes(myName), .. round1]);
                byte[][] round2 = Pack(participant.CreateRound2PayloadToSend());
                participant.ValidateRound2PayloadReceived(UnpackRound2(peerId, Receive(stream, Step.Round2, 3)));
                Send(stream, Step.Round2, round2);
                var key = participant.CalculateKeyingMaterial();
                byte[] proof = participant.CreateRound3PayloadToSend(key).MacTag.ToByteArray();
                participant.ValidateRound3PayloadReceived(new JPakeRound3Payload(peerId, SignedNumber(Receive(stream, Step.Round3, 1)[0])), key);
                success = true;
                Send(stream, Step.Round3, [proof]);
                return new PairingResult(Guid.NewGuid(), peerName, peerFingerprint);
            }
        }
        catch (Exception e) when (IsProofFailure(e))
        {
            Refuse(stream, PairingFailure.WrongCode, TimeSpan.Zero);
            throw new PairingException(PairingFailure.WrongCode, inner: e);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            throw new PairingException(PairingFailure.ConnectionLost, inner: e);
        }
        finally
        {
            desk.End(success);
        }
    }

    public static void Accept(Stream stream, Guid sessionId) => Send(stream, Step.Accepted, [sessionId.ToByteArray()]);

    public static void Refuse(Stream stream, PairingFailure failure, TimeSpan retryAfter)
    {
        try
        {
            byte[] seconds = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(seconds, (int)Math.Ceiling(retryAfter.TotalSeconds));
            Send(stream, Step.Refused, [[(byte)failure], seconds]);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // L'autre PC est déjà parti.
        }
    }

    // ---- Nombres J-PAKE ----

    private static BigInteger Number(byte[] bytes) => new(1, bytes);

    /// <summary>La preuve finale est un code d'authentification que BouncyCastle représente par un nombre signé, donc parfois négatif.</summary>
    private static BigInteger SignedNumber(byte[] bytes) => new(bytes);

    private static byte[][] Pack(JPakeRound1Payload p) =>
        [.. new[] { p.Gx1, p.Gx2, p.KnowledgeProofForX1[0], p.KnowledgeProofForX1[1], p.KnowledgeProofForX2[0], p.KnowledgeProofForX2[1] }.Select(n => n.ToByteArrayUnsigned())];

    private static byte[][] Pack(JPakeRound2Payload p) =>
        [p.A.ToByteArrayUnsigned(), p.KnowledgeProofForX2s[0].ToByteArrayUnsigned(), p.KnowledgeProofForX2s[1].ToByteArrayUnsigned()];

    /// <summary>Le nom de l'autre participant n'est pas lu dans le message : c'est celui qu'on exige.</summary>
    private static JPakeRound1Payload UnpackRound1(string peerId, byte[][] f) =>
        new(peerId, Number(f[1]), Number(f[2]), [Number(f[3]), Number(f[4])], [Number(f[5]), Number(f[6])]);

    private static JPakeRound2Payload UnpackRound2(string peerId, byte[][] f) => new(peerId, Number(f[0]), [Number(f[1]), Number(f[2])]);

    // ---- Messages : étape (1 octet), longueur totale (2 octets), puis champs précédés de leur longueur ----

    private static void Send(Stream stream, Step step, byte[][] fields)
    {
        byte[] message = new byte[3 + fields.Sum(f => 2 + f.Length)];
        message[0] = (byte)step;
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(1), (ushort)(message.Length - 3));
        int at = 3;
        foreach (byte[] field in fields)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(at), (ushort)field.Length);
            field.CopyTo(message.AsSpan(at + 2));
            at += 2 + field.Length;
        }
        stream.Write(message, 0, message.Length);
    }

    private static byte[][] Receive(Stream stream, Step expected, int fieldCount)
    {
        byte[] header = new byte[3];
        stream.ReadExactly(header);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(1));
        if (length > MaxMessage) throw new IOException("Message d'association trop long.");
        byte[] body = new byte[length];
        stream.ReadExactly(body);
        var fields = new List<byte[]>();
        for (int at = 0; at < length;)
        {
            if (at + 2 > length) throw new IOException("Message d'association incomplet.");
            int size = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(at));
            if (at + 2 + size > length) throw new IOException("Message d'association incomplet.");
            fields.Add(body[(at + 2)..(at + 2 + size)]);
            at += 2 + size;
        }
        if (header[0] == (byte)Step.Refused && fields is [[var failure], { Length: 4 } seconds])
            throw new PairingException(Enum.IsDefined((PairingFailure)failure) ? (PairingFailure)failure : PairingFailure.ConnectionLost,
                TimeSpan.FromSeconds(Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(seconds), 0, 3600)));
        if (header[0] != (byte)expected || fields.Count != fieldCount) throw new IOException("Message d'association inattendu.");
        return [.. fields];
    }

    /// <summary>Coupe la connexion si l'échange traîne.</summary>
    private sealed class Deadline(Stream stream, TimeSpan limit) : IDisposable
    {
        private readonly Timer _timer = new(_ => stream.Dispose(), null, limit, Timeout.InfiniteTimeSpan);
        public void Dispose() => _timer.Dispose();
    }
}
