using System.Security.Cryptography;
using PcSwitch.Core.IO;

namespace PcSwitch.TestHost;

/// <summary>Fabrique un faux « ancien PC » : beaucoup de petits fichiers, un très gros, des noms difficiles.</summary>
public static class TestData
{
    private static readonly string[] HardNames =
    [
        "été à la plage", "Noël 🎄 famille", "中文 文档", "Русский файл", "naïve façade œuvre", "emoji 👨‍👩‍👧‍👦 zwj", "a'b & c;d (1) [2] {3}",
        "e\u0301 décomposé", "💾🎮📷", "  espaces devant", "UPPER lower MiXeD", "100% réel #1 @maison", "عربى", "ａｂｃ pleine chasse",
    ];

    public sealed record Summary(long Files, long Bytes);

    /// <param name="smallFiles">Nombre de petits fichiers (0 à 64 Ko, 6 Ko en moyenne).</param>
    /// <param name="largeFileBytes">Taille du plus gros fichier.</param>
    /// <param name="mediumFiles">Ajoute six fichiers (65 Mo en tout) aux tailles proches des limites de blocs.</param>
    public static Summary Generate(string root, int smallFiles, long largeFileBytes, int seed = 1234, bool mediumFiles = true)
    {
        root = LongPath.Extend(LongPath.Normalize(root));
        Directory.CreateDirectory(root);
        long files = 0, bytes = 0;
        var baseTime = new DateTime(2015, 3, 1, 8, 0, 0, DateTimeKind.Utc);

        const int perFolder = 250;
        Parallel.For(0, (smallFiles + perFolder - 1) / perFolder, new ParallelOptions { MaxDegreeOfParallelism = 8 }, folderIndex =>
        {
            var random = new Random(seed + folderIndex);
            string hard = HardNames[folderIndex % HardNames.Length];
            string folder = $@"{root}\Petits\{folderIndex / 40:D2} {hard}\Dossier {folderIndex:D3} {hard}";
            Directory.CreateDirectory(folder);
            byte[] buffer = new byte[64 * 1024];
            int count = Math.Min(perFolder, smallFiles - folderIndex * perFolder);
            for (int i = 0; i < count; i++)
            {
                // Répartition réaliste : beaucoup de minuscules, quelques fichiers de plusieurs dizaines de Ko.
                int size = random.Next(100) switch { < 2 => 0, < 70 => random.Next(1, 4096), < 95 => random.Next(4096, 16384), _ => random.Next(16384, buffer.Length) };
                random.NextBytes(buffer.AsSpan(0, size));
                string file = $@"{folder}\{HardNames[i % HardNames.Length]} {i:D4}.{(i % 3 == 0 ? "txt" : i % 3 == 1 ? "jpg" : "données")}";
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1)) stream.Write(buffer, 0, size);
                Stamp(file, baseTime.AddMinutes(folderIndex * 1000L + i), random.Next(1, 5000));
                Interlocked.Increment(ref files);
                Interlocked.Add(ref bytes, size);
            }
        });

        // Chemins bien au-delà de 260 caractères.
        string deep = root + @"\Chemins longs";
        for (int i = 0; i < 9; i++) deep += $@"\niveau {i} avec un nom de dossier volontairement très long pour dépasser la limite";
        Directory.CreateDirectory(deep);
        for (int i = 0; i < 20; i++) Write($@"{deep}\fichier profond {i} 🎈.bin", RandomBytes(seed + 50_000 + i, 3000 + i), i);
        string longName = new string('n', 240) + " fin.txt";
        Write($@"{root}\{longName}", RandomBytes(seed + 60_000, 100), 3);

        // Tailles autour des limites de blocs (4 Mo).
        const int block = 4 * 1024 * 1024;
        foreach (long size in mediumFiles ? new long[] { block - 1, block, block + 1, 2L * block, 2L * block + 12345, 37L * 1024 * 1024 } : [])
            WriteLarge($@"{root}\Moyens\bloc {size}.bin", size, seed + (int)(size % 9973));

        // Particularités : caché, lecture seule, dossier vide, sans extension.
        Write($@"{root}\Divers\caché.txt", RandomBytes(1, 500), 5, FileAttributes.Hidden);
        Write($@"{root}\Divers\lecture seule.txt", RandomBytes(2, 500), 6, FileAttributes.ReadOnly);
        Write($@"{root}\Divers\sans extension", RandomBytes(3, 500), 7);
        Write($@"{root}\Divers\.point devant", RandomBytes(4, 500), 8);
        Directory.CreateDirectory($@"{root}\Divers\dossier vide\encore vide");

        if (largeFileBytes > 0) WriteLarge($@"{root}\Très gros fichier 🎬.mkv", largeFileBytes, seed + 99);
        return new Summary(files, bytes);

        void Write(string path, byte[] content, int day, FileAttributes attributes = FileAttributes.Normal)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
            Stamp(path, baseTime.AddDays(day), day + 1);
            if (attributes != FileAttributes.Normal) File.SetAttributes(path, attributes);
            Interlocked.Increment(ref files);
            Interlocked.Add(ref bytes, content.Length);
        }

        void WriteLarge(string path, long size, int fileSeed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Contenu pseudo-aléatoire rapide : un bloc aléatoire « tamponné » avec le numéro de bloc, donc aucun bloc identique.
            byte[] data = RandomBytes(fileSeed, block);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1))
            {
                long written = 0;
                for (long index = 0; written < size; index++)
                {
                    BitConverter.TryWriteBytes(data.AsSpan(0, 8), index);
                    BitConverter.TryWriteBytes(data.AsSpan(block / 2, 8), ~index);
                    int n = (int)Math.Min(block, size - written);
                    stream.Write(data, 0, n);
                    written += n;
                }
            }
            Stamp(path, baseTime.AddDays(900), 777);
            Interlocked.Increment(ref files);
            Interlocked.Add(ref bytes, size);
        }
    }

    private static byte[] RandomBytes(int seed, int size)
    {
        byte[] data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static void Stamp(string path, DateTime modified, int createdMinutesBefore)
    {
        // Dates avec des centaines de nanosecondes, pour vérifier qu'aucune précision n'est perdue.
        File.SetCreationTimeUtc(path, modified.AddMinutes(-createdMinutesBefore).AddTicks(1234567));
        File.SetLastWriteTimeUtc(path, modified.AddTicks(7654321));
    }
}

/// <summary>Photographie complète d'un dossier : noms, tailles, dates, attributs et empreinte de chaque fichier.</summary>
public sealed class FolderSnapshot
{
    public sealed record Item(bool IsDirectory, long Size, long Creation, long LastWrite, uint Attributes, string Sha256);

    public SortedDictionary<string, Item> Items { get; } = new(StringComparer.Ordinal);

    public static FolderSnapshot Take(string root, bool withHashes = true)
    {
        var snapshot = new FolderSnapshot();
        string normalized = LongPath.Normalize(root);
        var pending = new Stack<string>([""]);
        var files = new List<(string Relative, DirectoryItem Item)>();
        var items = new List<DirectoryItem>();
        while (pending.TryPop(out string? directory))
        {
            int error = DirectoryLister.List(directory.Length == 0 ? normalized : LongPath.Combine(normalized, directory), items, out var self);
            if (error != 0) throw new WindowsIoException(error, "Lecture du dossier", directory);
            if (directory.Length > 0 && self is { } exact)
                snapshot.Items[directory] = snapshot.Items[directory] with { Creation = exact.CreationTime, LastWrite = exact.LastWriteTime };
            foreach (var item in items)
            {
                string relative = directory.Length == 0 ? item.Name : directory + "\\" + item.Name;
                if (item.IsDirectory)
                {
                    snapshot.Items[relative] = new Item(true, 0, item.CreationTime, item.LastWriteTime, item.Attributes, item.IsLink ? "lien" : "");
                    if (!item.IsLink) pending.Push(relative);
                }
                else
                {
                    files.Add((relative, item));
                }
            }
        }
        var hashed = files.AsParallel().WithDegreeOfParallelism(8).Select(f => (f.Relative, Value: new Item(false, f.Item.Size, f.Item.CreationTime,
            f.Item.LastWriteTime, f.Item.Attributes, withHashes ? HashFile(LongPath.Combine(normalized, f.Relative)) : ""))).ToList();
        foreach (var (relative, value) in hashed) snapshot.Items[relative] = value;
        return snapshot;
    }

    public static string HashFile(string path)
    {
        using var stream = new FileStream(LongPath.Extend(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>Différences avec une autre photographie (vide = strictement identique).</summary>
    public List<string> Differences(FolderSnapshot other, bool compareDirectoryDates = true, int max = 20)
    {
        const uint kept = FileAttributesEx.Preserved;
        var found = new List<string>();
        foreach (string path in Items.Keys.Union(other.Items.Keys).Order(StringComparer.Ordinal))
        {
            if (found.Count >= max) break;
            if (!Items.TryGetValue(path, out var a)) { found.Add("en trop : " + path); continue; }
            if (!other.Items.TryGetValue(path, out var b)) { found.Add("manquant : " + path); continue; }
            if (a.IsDirectory != b.IsDirectory) found.Add("nature différente : " + path);
            else if (a.Size != b.Size) found.Add($"taille {a.Size} / {b.Size} : {path}");
            else if (a.Sha256 != b.Sha256) found.Add("contenu différent : " + path);
            else if ((!a.IsDirectory || compareDirectoryDates) && a.LastWrite != b.LastWrite) found.Add($"date de modification {a.LastWrite} / {b.LastWrite} : {path}");
            else if ((!a.IsDirectory || compareDirectoryDates) && a.Creation != b.Creation) found.Add($"date de création {a.Creation} / {b.Creation} : {path}");
            else if (!a.IsDirectory && (a.Attributes & kept) != (b.Attributes & kept)) found.Add($"attributs {a.Attributes & kept:x} / {b.Attributes & kept:x} : {path}");
        }
        return found;
    }
}
