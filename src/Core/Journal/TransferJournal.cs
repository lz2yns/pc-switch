using Microsoft.Data.Sqlite;
using PcSwitch.Core.Steam;

namespace PcSwitch.Core.Journal;

/// <summary>Un fichier en cours de traitement sur le nouveau PC.</summary>
public sealed class FileEntry
{
    public required long Id { get; init; }
    public required int RootId { get; init; }

    /// <summary>Chemin relatif sur l'ancien PC.</summary>
    public required string Path { get; init; }

    public long Size { get; set; }
    public long LastWriteTime { get; set; }
    public long CreationTime { get; set; }
    public uint Attributes { get; set; }
    public FileState State { get; set; }

    /// <summary>Octets relus et validés sur le disque (fin du dernier bloc validé).</summary>
    public long Validated { get; set; }

    /// <summary>Chemin relatif définitif sur le nouveau PC (peut différer en cas de conflit de noms).</summary>
    public string? Destination { get; set; }

    public byte[]? Sha256 { get; set; }
    public int Attempts { get; set; }

    /// <summary>Coupures de suite au même endroit, sans avancer.</summary>
    internal int Stalls { get; set; }
    internal long StalledAt { get; set; }
}

public sealed record JournalTotals
{
    public long Files { get; init; }
    public long Bytes { get; init; }
    public long CopiedFiles { get; init; }
    public long CopiedBytes { get; init; }
    public long IdenticalFiles { get; init; }
    public long IdenticalBytes { get; init; }
    public long FailedFiles { get; init; }
    public long FailedBytes { get; init; }
    public long NotCopiedFiles { get; init; }
    public long NotCopiedBytes { get; init; }

    /// <summary>Octets déjà validés de fichiers dont la copie n'est pas terminée.</summary>
    public long PartialBytes { get; init; }

    public long FinishedFiles => CopiedFiles + IdenticalFiles + FailedFiles + NotCopiedFiles;
    public long FinishedBytes => CopiedBytes + IdenticalBytes + FailedBytes + NotCopiedBytes;
}

public sealed record FailedFile(int RootId, string Path, long Size, Reason Reason, string? Detail);

/// <summary>Élément de l'ancien PC que l'utilisateur n'a pas coché, rappelé dans le rapport.</summary>
public sealed record NotChosenItem(string Label, string OriginalPath, long Files, long Bytes);

public sealed record RenamedFile(int RootId, string Path, string Destination);

/// <summary>Ordre de passage d'un fichier.</summary>
internal enum WorkTurn
{
    Small = 0,
    Large = 1,

    /// <summary>Fiche d'un jeu Steam : elle le déclare installé, et ne doit donc arriver qu'après tout le reste.</summary>
    Last = 2,
}

/// <summary>
/// Journal du transfert, tenu par le nouveau PC : état de chaque fichier et dernier bloc validé.
/// C'est lui qui permet de reprendre exactement où l'on s'était arrêté.
/// </summary>
public sealed class TransferJournal : IDisposable
{
    /// <summary>Au-delà de cette taille, un fichier est copié bloc par bloc avec reprise possible au milieu.</summary>
    public const int LargeFileThreshold = 4 * 1024 * 1024;

    private readonly SqliteConnection _write;
    private readonly SqliteConnection _read;
    private readonly Lock _writeGate = new();
    private readonly Lock _readGate = new();
    private readonly Statement _validated, _verified, _finished, _failed, _reset, _readWork, _directoryCreated;

    private TransferJournal(string file)
    {
        FilePath = file;
        _write = Database.Open(file);
        Database.Execute(_write, """
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS roots(id INTEGER PRIMARY KEY, kind INTEGER NOT NULL, label TEXT NOT NULL, original TEXT NOT NULL,
                files INTEGER NOT NULL, bytes INTEGER NOT NULL, destination TEXT);
            CREATE TABLE IF NOT EXISTS files(
                id INTEGER PRIMARY KEY,
                root INTEGER NOT NULL,
                path TEXT NOT NULL,
                size INTEGER NOT NULL,
                mtime INTEGER NOT NULL,
                ctime INTEGER NOT NULL,
                attrs INTEGER NOT NULL,
                large INTEGER NOT NULL,
                state INTEGER NOT NULL DEFAULT 0,
                validated INTEGER NOT NULL DEFAULT 0,
                dest TEXT,
                sha256 BLOB,
                attempts INTEGER NOT NULL DEFAULT 0,
                reason INTEGER NOT NULL DEFAULT 0,
                detail TEXT,
                finished INTEGER);
            CREATE INDEX IF NOT EXISTS ix_files_todo ON files(large, id) WHERE state = 0;
            CREATE INDEX IF NOT EXISTS ix_files_active ON files(state, id) WHERE state IN (1, 2, 5, 6);
            CREATE TABLE IF NOT EXISTS dirs(id INTEGER PRIMARY KEY, root INTEGER NOT NULL, path TEXT NOT NULL,
                mtime INTEGER NOT NULL, ctime INTEGER NOT NULL, attrs INTEGER NOT NULL, created INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS ix_dirs ON dirs(root, path);
            CREATE TABLE IF NOT EXISTS skipped(id INTEGER PRIMARY KEY, root INTEGER NOT NULL, path TEXT NOT NULL,
                isdir INTEGER NOT NULL, size INTEGER NOT NULL, reason INTEGER NOT NULL);
            """);
        _read = Database.Open(file);
        _validated = new Statement(_write, "UPDATE files SET state=1,validated=$v,dest=$d,size=$s,mtime=$m,ctime=$c,attrs=$a WHERE id=$i", "$v", "$d", "$s", "$m", "$c", "$a", "$i");
        _verified = new Statement(_write, "UPDATE files SET state=2,validated=$s,dest=$d,size=$s,mtime=$m,ctime=$c,attrs=$a,sha256=$h WHERE id=$i", "$s", "$d", "$m", "$c", "$a", "$h", "$i");
        _finished = new Statement(_write, "UPDATE files SET state=$t,dest=$d,size=$s,sha256=$h,reason=0,detail=NULL,finished=$f WHERE id=$i", "$t", "$d", "$s", "$h", "$f", "$i");
        _failed = new Statement(_write, "UPDATE files SET state=$t,reason=$r,detail=$x,attempts=$n,validated=0,dest=NULL,finished=$f WHERE id=$i", "$t", "$r", "$x", "$n", "$f", "$i");
        _reset = new Statement(_write, "UPDATE files SET state=0,validated=0,dest=NULL,attempts=$n WHERE id=$i", "$n", "$i");
        _directoryCreated = new Statement(_write, "UPDATE dirs SET created=1 WHERE root=$r AND path=$p", "$r", "$p");
        _readWork = new Statement(_read, $"SELECT {EntryColumns} FROM files WHERE state=0 AND large=$l AND id>$i ORDER BY id LIMIT $n", "$l", "$i", "$n");
    }

    private const string EntryColumns = "id,root,path,size,mtime,ctime,attrs,state,validated,dest,sha256,attempts";

    public string FilePath { get; }

    public static TransferJournal Create(string file)
    {
        Database.Delete(file);
        var journal = new TransferJournal(file);
        journal.SetMeta("etiquette", Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)));
        return journal;
    }

    public static TransferJournal Open(string file) => new(file);

    public static void Delete(string file) => Database.Delete(file);

    /// <summary>Marque propre à cette session, présente dans le nom de ses fichiers partiels.</summary>
    public string SessionTag => GetMeta("etiquette") ?? throw new InvalidDataException("Journal incomplet : étiquette absente.");

    // ---- Informations générales ----

    public string? GetMeta(string key)
    {
        lock (_readGate)
        {
            using var query = new Statement(_read, "SELECT value FROM meta WHERE key=$k", "$k");
            using var reader = query.Read(key);
            return reader.Read() && !reader.IsDBNull(0) ? reader.GetString(0) : null;
        }
    }

    public void SetMeta(string key, string? value)
    {
        lock (_writeGate)
        {
            using var command = new Statement(_write, "INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", "$k", "$v");
            command.Run(null, key, value);
        }
    }

    // ---- Réception de la liste ----

    public void SaveRoots(IEnumerable<TransferRoot> roots) => InTransaction(t =>
    {
        using var command = new Statement(_write, """
            INSERT INTO roots(id,kind,label,original,files,bytes) VALUES($i,$k,$l,$o,$f,$b)
            ON CONFLICT(id) DO UPDATE SET kind=excluded.kind,label=excluded.label,original=excluded.original,files=excluded.files,bytes=excluded.bytes
            """, "$i", "$k", "$l", "$o", "$f", "$b");
        foreach (var root in roots) command.Run(t, root.Id, (int)root.Kind, root.Label, root.OriginalPath, root.Files, root.Bytes);
    });

    public IReadOnlyList<TransferRoot> ReadRoots() => Query("SELECT id,kind,label,original,files,bytes FROM roots ORDER BY id",
        r => new TransferRoot(r.GetInt32(0), (RootKind)r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5)));

    /// <summary>Emplacement choisi sur le nouveau PC. Il est figé dans le journal pour rester le même après un redémarrage.</summary>
    public void SaveDestination(int rootId, string directory) => InTransaction(t =>
    {
        using var command = new Statement(_write, "UPDATE roots SET destination=$d WHERE id=$i", "$d", "$i");
        command.Run(t, directory, rootId);
    });

    public IReadOnlyDictionary<int, string> ReadDestinations() =>
        Query("SELECT id,destination FROM roots WHERE destination IS NOT NULL", r => (r.GetInt32(0), r.GetString(1))).ToDictionary(x => x.Item1, x => x.Item2);

    public void AddFiles(IReadOnlyList<ManifestFile> files) => InTransaction(t =>
    {
        using var command = new Statement(_write, "INSERT OR IGNORE INTO files(id,root,path,size,mtime,ctime,attrs,large) VALUES($i,$r,$p,$s,$m,$c,$a,$l)",
            "$i", "$r", "$p", "$s", "$m", "$c", "$a", "$l");
        var games = ReadRoots().Where(r => r.Kind == RootKind.SteamGame).Select(r => r.Id).ToHashSet();
        foreach (var f in files)
        {
            var turn = games.Contains(f.RootId) && SteamFiles.IsManifest(f.Path) ? WorkTurn.Last : f.Size > LargeFileThreshold ? WorkTurn.Large : WorkTurn.Small;
            command.Run(t, f.Id, f.RootId, f.Path, f.Size, f.LastWriteTime, f.CreationTime, (long)f.Attributes, (int)turn);
        }
    });

    public void AddDirectories(IReadOnlyList<ManifestDirectory> directories) => InTransaction(t =>
    {
        using var command = new Statement(_write, "INSERT OR IGNORE INTO dirs(id,root,path,mtime,ctime,attrs) VALUES($i,$r,$p,$m,$c,$a)", "$i", "$r", "$p", "$m", "$c", "$a");
        foreach (var d in directories) command.Run(t, d.Id, d.RootId, d.Path, d.LastWriteTime, d.CreationTime, (long)d.Attributes);
    });

    public void AddSkipped(IReadOnlyList<SkippedItem> items) => InTransaction(t =>
    {
        using var command = new Statement(_write, "INSERT OR IGNORE INTO skipped(id,root,path,isdir,size,reason) VALUES($i,$r,$p,$d,$s,$w)", "$i", "$r", "$p", "$d", "$s", "$w");
        foreach (var s in items) command.Run(t, s.Id, s.RootId, s.Path, s.IsDirectory ? 1 : 0, s.Size, (int)s.Reason);
    });

    /// <summary>Ce qui a été reçu de la liste, à comparer avec ce que l'ancien PC annonce avoir envoyé.</summary>
    public (long Directories, long Skipped, long Files, long Bytes) CountList() =>
        (Scalar("SELECT COUNT(*) FROM dirs"), Scalar("SELECT COUNT(*) FROM skipped"), Scalar("SELECT COUNT(*) FROM files"), Scalar("SELECT IFNULL(SUM(size),0) FROM files"));

    public long LastFileId => Scalar("SELECT IFNULL(MAX(id),0) FROM files");
    public long LastDirectoryId => Scalar("SELECT IFNULL(MAX(id),0) FROM dirs");
    public long LastSkippedId => Scalar("SELECT IFNULL(MAX(id),0) FROM skipped");

    // ---- Avancement de la copie ----

    /// <summary>Fichiers à garder pour la fin et pas encore commencés.</summary>
    internal long CountLast() => Scalar($"SELECT COUNT(*) FROM files WHERE state=0 AND large={(int)WorkTurn.Last}");

    /// <summary>Éléments dont au moins un fichier est arrivé.</summary>
    internal IReadOnlySet<int> ReadArrivedRoots() => ReadRootsWith("");

    /// <summary>Jeux Steam dont la fiche, copiée après tout le reste, est arrivée : Steam les verra installés.</summary>
    internal IReadOnlySet<int> ReadCompleteGames() => ReadRootsWith($" AND large={(int)WorkTurn.Last}");

    private HashSet<int> ReadRootsWith(string condition) =>
        [.. Query($"SELECT DISTINCT root FROM files WHERE state IN ({(int)FileState.Copied},{(int)FileState.Identical}){condition}", r => r.GetInt32(0))];

    internal List<FileEntry> ReadWork(WorkTurn turn, long afterId, int count)
    {
        lock (_readGate)
        {
            using var reader = _readWork.Read((int)turn, afterId, count);
            var rows = new List<FileEntry>(count);
            while (reader.Read()) rows.Add(ReadEntry(reader));
            return rows;
        }
    }

    internal List<FileEntry> ReadInState(FileState state) => Query($"SELECT {EntryColumns} FROM files WHERE state={(int)state} ORDER BY id", ReadEntry);

    public FileEntry? Find(long id) => Query($"SELECT {EntryColumns} FROM files WHERE id={id}", ReadEntry).FirstOrDefault();

    /// <summary>Fichiers terminés récemment, à contrôler après une coupure de courant : les petits d'un côté, les gros de l'autre.</summary>
    internal (List<FileEntry> Small, List<FileEntry> Large) ReadCopiedSince(long finishedTicks)
    {
        var rows = Query($"SELECT {EntryColumns} FROM files WHERE state={(int)FileState.Copied} AND finished>={finishedTicks} ORDER BY id", ReadEntry);
        return (rows.FindAll(e => e.Size <= LargeFileThreshold), rows.FindAll(e => e.Size > LargeFileThreshold));
    }

    internal long LastFinishedTicks => Scalar($"SELECT IFNULL(MAX(finished),0) FROM files WHERE state={(int)FileState.Copied}");

    /// <summary>Note le dernier bloc validé d'un gros fichier. À appeler seulement une fois ces blocs réellement sur le disque.</summary>
    internal void SaveValidated(FileEntry e) => InTransaction(t =>
        _validated.Run(t, e.Validated, e.Destination, e.Size, e.LastWriteTime, e.CreationTime, (long)e.Attributes, e.Id));

    internal void SaveVerified(IReadOnlyList<FileEntry> entries) => InTransaction(t =>
    {
        foreach (var e in entries) _verified.Run(t, e.Size, e.Destination, e.LastWriteTime, e.CreationTime, (long)e.Attributes, e.Sha256, e.Id);
    });

    internal void SaveFinished(IReadOnlyList<FileEntry> entries) => InTransaction(t =>
    {
        long now = DateTime.UtcNow.Ticks;
        foreach (var e in entries) _finished.Run(t, (int)e.State, e.Destination, e.Size, e.Sha256, now, e.Id);
    });

    internal void SaveFailed(FileEntry e, Reason reason, string? detail) => InTransaction(t =>
        _failed.Run(t, (int)(Reasons.IsError(reason) ? FileState.Failed : FileState.NotCopied), (int)reason, detail, e.Attempts, DateTime.UtcNow.Ticks, e.Id));

    /// <summary>Remet un fichier à zéro : il sera recopié entièrement.</summary>
    internal void SaveReset(FileEntry e) => InTransaction(t => _reset.Run(t, e.Attempts, e.Id));

    internal void SaveDirectoryCreated(int rootId, string path) => InTransaction(t => _directoryCreated.Run(t, rootId, path));

    /// <summary>« Réessayer les erreurs » : les fichiers en échec redeviennent à copier.</summary>
    public int RetryFailed()
    {
        lock (_writeGate)
        {
            using var command = new Statement(_write, $"UPDATE files SET state=0,attempts=0,validated=0,dest=NULL WHERE state={(int)FileState.Failed}");
            return command.Run(null);
        }
    }

    // ---- Bilan ----

    public JournalTotals ReadTotals()
    {
        var rows = Query("SELECT state,COUNT(*),IFNULL(SUM(size),0),IFNULL(SUM(validated),0) FROM files GROUP BY state",
            r => (State: (FileState)r.GetInt32(0), Count: r.GetInt64(1), Bytes: r.GetInt64(2), Validated: r.GetInt64(3)));
        long Count(FileState s) => rows.Where(r => r.State == s).Sum(r => r.Count);
        long Bytes(FileState s) => rows.Where(r => r.State == s).Sum(r => r.Bytes);
        return new JournalTotals
        {
            Files = rows.Sum(r => r.Count),
            Bytes = rows.Sum(r => r.Bytes),
            CopiedFiles = Count(FileState.Copied),
            CopiedBytes = Bytes(FileState.Copied),
            IdenticalFiles = Count(FileState.Identical),
            IdenticalBytes = Bytes(FileState.Identical),
            FailedFiles = Count(FileState.Failed),
            FailedBytes = Bytes(FileState.Failed),
            NotCopiedFiles = Count(FileState.NotCopied),
            NotCopiedBytes = Bytes(FileState.NotCopied),
            PartialBytes = rows.Where(r => r.State is FileState.InProgress or FileState.Verified).Sum(r => r.Validated),
        };
    }

    public IReadOnlyList<FailedFile> ReadFailures(FileState state = FileState.Failed) =>
        Query($"SELECT root,path,size,reason,detail FROM files WHERE state={(int)state} ORDER BY root,path",
            r => new FailedFile(r.GetInt32(0), r.GetString(1), r.GetInt64(2), (Reason)r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4)));

    public IReadOnlyList<RenamedFile> ReadRenamed() =>
        Query($"SELECT root,path,dest FROM files WHERE state={(int)FileState.Copied} AND dest<>path ORDER BY root,path",
            r => new RenamedFile(r.GetInt32(0), r.GetString(1), r.GetString(2)));

    public IReadOnlyList<SkippedItem> ReadSkipped() =>
        Query("SELECT id,root,path,isdir,size,reason FROM skipped ORDER BY reason,root,path",
            r => new SkippedItem(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3) != 0, r.GetInt64(4), (Reason)r.GetInt32(5)));

    /// <summary>Fichiers bien arrivés d'un ensemble, avec leur nom définitif.</summary>
    public IReadOnlyList<string> ReadArrived(int rootId, int max) =>
        Query($"SELECT IFNULL(dest,path) FROM files WHERE root={rootId} AND state IN ({(int)FileState.Copied},{(int)FileState.Identical}) ORDER BY id LIMIT {max}", r => r.GetString(0));

    /// <summary>Éléments écartés dès l'analyse, comptés par raison.</summary>
    public IReadOnlyDictionary<Reason, long> CountSkipped() =>
        Query("SELECT reason,COUNT(*) FROM skipped GROUP BY reason", r => ((Reason)r.GetInt32(0), r.GetInt64(1))).ToDictionary(x => x.Item1, x => x.Item2);

    /// <summary>Passe en revue les fichiers dans cet état, un par un, sans les garder en mémoire (ils peuvent être des centaines de milliers).</summary>
    public void Visit(FileState state, Action<FailedFile> visit)
    {
        lock (_readGate)
        {
            using var query = new Statement(_read, $"SELECT root,path,size,reason,detail FROM files WHERE state={(int)state} ORDER BY root,path");
            using var r = query.Read();
            while (r.Read()) visit(new FailedFile(r.GetInt32(0), r.GetString(1), r.GetInt64(2), (Reason)r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4)));
        }
    }

    /// <summary>Dossiers de la liste, du plus profond au moins profond (ordre voulu pour régler les dates).</summary>
    internal List<(ManifestDirectory Directory, bool Created)> ReadDirectoriesDeepestFirst()
    {
        var rows = Query("SELECT id,root,path,mtime,ctime,attrs,created FROM dirs",
            r => (new ManifestDirectory(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), (uint)r.GetInt64(5)), r.GetInt32(6) != 0));
        rows.Sort((a, b) => b.Item1.Path.Count(c => c == '\\').CompareTo(a.Item1.Path.Count(c => c == '\\')));
        return rows;
    }

    /// <summary>Écrit tout sur le disque (avant une pause ou une fermeture).</summary>
    public void Checkpoint()
    {
        lock (_writeGate) Database.Execute(_write, "PRAGMA wal_checkpoint(TRUNCATE);");
    }

    // ---- Outils internes ----

    private void InTransaction(Action<SqliteTransaction> work)
    {
        lock (_writeGate)
        {
            using var transaction = _write.BeginTransaction();
            work(transaction);
            transaction.Commit();
        }
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> map)
    {
        lock (_readGate)
        {
            using var query = new Statement(_read, sql);
            using var reader = query.Read();
            var rows = new List<T>();
            while (reader.Read()) rows.Add(map(reader));
            return rows;
        }
    }

    private long Scalar(string sql) => Query(sql, r => r.GetInt64(0)).FirstOrDefault();

    private static FileEntry ReadEntry(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0),
        RootId = r.GetInt32(1),
        Path = r.GetString(2),
        Size = r.GetInt64(3),
        LastWriteTime = r.GetInt64(4),
        CreationTime = r.GetInt64(5),
        Attributes = (uint)r.GetInt64(6),
        State = (FileState)r.GetInt32(7),
        Validated = r.GetInt64(8),
        Destination = r.IsDBNull(9) ? null : r.GetString(9),
        Sha256 = r.IsDBNull(10) ? null : (byte[])r[10],
        Attempts = r.GetInt32(11),
    };

    public void Dispose()
    {
        lock (_writeGate)
        {
            foreach (var s in new[] { _validated, _verified, _finished, _failed, _reset, _directoryCreated }) s.Dispose();
            _write.Dispose();
        }
        lock (_readGate)
        {
            _readWork.Dispose();
            _read.Dispose();
        }
    }
}
