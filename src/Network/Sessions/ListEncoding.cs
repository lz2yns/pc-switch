using System.Text;
using PcSwitch.Core;
using PcSwitch.Core.Journal;

namespace PcSwitch.Network.Sessions;

/// <summary>Forme compacte de la liste des fichiers pour son envoi. La lecture se méfie de tout : elle vient du réseau.</summary>
internal static class ListEncoding
{
    /// <summary>Longueur maximale d'un chemin Windows.</summary>
    private const int MaxPath = 32_767;

    private static byte[] Encode<T>(IReadOnlyList<T> rows, Action<BinaryWriter, T> write)
    {
        using var memory = new MemoryStream(rows.Count * 96);
        using var writer = new BinaryWriter(memory, Encoding.Unicode);
        writer.Write(rows.Count);
        foreach (var row in rows) write(writer, row);
        return memory.ToArray();
    }

    private static List<T> Decode<T>(byte[] data, Func<BinaryReader, T> read)
    {
        using var reader = new BinaryReader(new MemoryStream(data), Encoding.Unicode);
        try
        {
            int count = reader.ReadInt32();
            if (count is < 0 or > ManifestTransfer.PageSize) throw new IOException("Liste invalide.");
            var rows = new List<T>(count);
            for (int i = 0; i < count; i++) rows.Add(read(reader));
            return rows;
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        {
            throw new IOException("Liste invalide.", e);
        }
    }

    // UTF-16 tel quel : certains noms de fichiers contiennent des caractères isolés qu'un autre codage abîmerait.
    private static void WritePath(BinaryWriter w, string path)
    {
        w.Write((ushort)path.Length);
        foreach (char c in path) w.Write((ushort)c);
    }

    private static string ReadPath(BinaryReader r)
    {
        int length = r.ReadUInt16();
        if (length > MaxPath) throw new IOException("Chemin trop long.");
        return string.Create(length, r, static (span, reader) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = (char)reader.ReadUInt16();
        });
    }

    private static long ReadId(BinaryReader r) => r.ReadInt64() is var id and > 0 ? id : throw new IOException("Numéro invalide.");
    private static long ReadSize(BinaryReader r) => r.ReadInt64() is var size and >= 0 ? size : throw new IOException("Taille invalide.");

    public static byte[] Encode(IReadOnlyList<ManifestFile> files) => Encode(files, static (w, f) =>
    {
        w.Write(f.Id);
        w.Write(f.RootId);
        WritePath(w, f.Path);
        w.Write(f.Size);
        w.Write(f.LastWriteTime);
        w.Write(f.CreationTime);
        w.Write(f.Attributes);
    });

    public static List<ManifestFile> DecodeFiles(byte[] data) =>
        Decode(data, static r => new ManifestFile(ReadId(r), r.ReadInt32(), ReadPath(r), ReadSize(r), r.ReadInt64(), r.ReadInt64(), r.ReadUInt32()));

    public static byte[] Encode(IReadOnlyList<ManifestDirectory> directories) => Encode(directories, static (w, d) =>
    {
        w.Write(d.Id);
        w.Write(d.RootId);
        WritePath(w, d.Path);
        w.Write(d.LastWriteTime);
        w.Write(d.CreationTime);
        w.Write(d.Attributes);
    });

    public static List<ManifestDirectory> DecodeDirectories(byte[] data) =>
        Decode(data, static r => new ManifestDirectory(ReadId(r), r.ReadInt32(), ReadPath(r), r.ReadInt64(), r.ReadInt64(), r.ReadUInt32()));

    public static byte[] Encode(IReadOnlyList<SkippedItem> items) => Encode(items, static (w, s) =>
    {
        w.Write(s.Id);
        w.Write(s.RootId);
        WritePath(w, s.Path);
        w.Write(s.IsDirectory);
        w.Write(s.Size);
        w.Write((int)s.Reason);
    });

    public static List<SkippedItem> DecodeSkipped(byte[] data) =>
        Decode(data, static r => new SkippedItem(ReadId(r), r.ReadInt32(), ReadPath(r), r.ReadBoolean(), ReadSize(r), (Reason)r.ReadInt32()));
}
