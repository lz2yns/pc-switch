using System.Buffers.Binary;

namespace PcSwitch.Core.Engine;

/// <summary>Messages échangés sur un flux de données. Demandes : nouveau PC → ancien ; réponses : ancien → nouveau.</summary>
internal enum LaneOp : byte
{
    Request = 1,
    Goodbye = 2,
    FileBegin = 16,
    Data = 17,
    FileEnd = 18,
    FileError = 19,
    Heartbeat = 20,
}

internal enum EndStatus : byte
{
    Ok = 0,

    /// <summary>Le fichier a changé pendant la lecture : ce qui a été envoyé est à jeter.</summary>
    Changed = 1,
    ReadFailed = 2,
}

/// <summary>Demande d'un fichier, à partir d'une position (reprise), ou de sa seule empreinte.</summary>
internal readonly record struct FileRequest(long FileId, bool HashOnly, long Offset, long ExpectedSize, long ExpectedWriteTime)
{
    public const int EncodedSize = 33;

    public void Write(Span<byte> target)
    {
        BinaryPrimitives.WriteInt64LittleEndian(target, FileId);
        target[8] = HashOnly ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt64LittleEndian(target[9..], Offset);
        BinaryPrimitives.WriteInt64LittleEndian(target[17..], ExpectedSize);
        BinaryPrimitives.WriteInt64LittleEndian(target[25..], ExpectedWriteTime);
    }

    public static FileRequest Read(ReadOnlySpan<byte> source) => new(
        BinaryPrimitives.ReadInt64LittleEndian(source),
        source[8] != 0,
        BinaryPrimitives.ReadInt64LittleEndian(source[9..]),
        BinaryPrimitives.ReadInt64LittleEndian(source[17..]),
        BinaryPrimitives.ReadInt64LittleEndian(source[25..]));
}

internal readonly record struct FileHeader(long FileId, long Size, long LastWriteTime, long CreationTime, uint Attributes, long Offset)
{
    public const int EncodedSize = 44;

    public void Write(Span<byte> target)
    {
        BinaryPrimitives.WriteInt64LittleEndian(target, FileId);
        BinaryPrimitives.WriteInt64LittleEndian(target[8..], Size);
        BinaryPrimitives.WriteInt64LittleEndian(target[16..], LastWriteTime);
        BinaryPrimitives.WriteInt64LittleEndian(target[24..], CreationTime);
        BinaryPrimitives.WriteUInt32LittleEndian(target[32..], Attributes);
        BinaryPrimitives.WriteInt64LittleEndian(target[36..], Offset);
    }

    public static FileHeader Read(ReadOnlySpan<byte> source) => new(
        BinaryPrimitives.ReadInt64LittleEndian(source),
        BinaryPrimitives.ReadInt64LittleEndian(source[8..]),
        BinaryPrimitives.ReadInt64LittleEndian(source[16..]),
        BinaryPrimitives.ReadInt64LittleEndian(source[24..]),
        BinaryPrimitives.ReadUInt32LittleEndian(source[32..]),
        BinaryPrimitives.ReadInt64LittleEndian(source[36..]));
}

/// <summary>L'autre PC n'a pas respecté le protocole : la connexion est coupée, jamais « devinée ».</summary>
public sealed class ProtocolException(string message) : IOException("Échange invalide : " + message);

/// <summary>Lecture tamponnée d'un flux de données.</summary>
internal sealed class WireReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[128 * 1024];
    private int _start, _end;

    /// <summary>Lit le code du message suivant ; false si l'autre côté a fermé proprement.</summary>
    public bool TryReadOp(out LaneOp op)
    {
        if (_start == _end && !Fill())
        {
            op = default;
            return false;
        }
        op = (LaneOp)_buffer[_start++];
        return true;
    }

    public void ReadExactly(Span<byte> target)
    {
        while (!target.IsEmpty)
        {
            int available = _end - _start;
            if (available > 0)
            {
                int n = Math.Min(available, target.Length);
                _buffer.AsSpan(_start, n).CopyTo(target);
                _start += n;
                target = target[n..];
            }
            else if (target.Length >= _buffer.Length)
            {
                // Gros bloc : lecture directe à destination, sans copie intermédiaire.
                int n = stream.Read(target);
                if (n == 0) throw new EndOfStreamException("Connexion fermée au milieu d'un message.");
                target = target[n..];
            }
            else if (!Fill())
            {
                throw new EndOfStreamException("Connexion fermée au milieu d'un message.");
            }
        }
    }

    public int ReadInt32()
    {
        Span<byte> raw = stackalloc byte[4];
        ReadExactly(raw);
        return BinaryPrimitives.ReadInt32LittleEndian(raw);
    }

    private bool Fill()
    {
        _start = 0;
        _end = stream.Read(_buffer);
        return _end > 0;
    }
}
