using System.Text.Json;
using Microsoft.Data.Sqlite;
using PcSwitch.Core.Scan;

namespace PcSwitch.Core.Journal;

/// <summary>
/// Liste des fichiers trouvés sur l'ancien PC. Elle est gardée sur disque : après un redémarrage,
/// l'ancien PC sait encore répondre aux demandes du nouveau.
/// </summary>
public sealed class SourceManifest : IScanSink, IDisposable
{
    private const int RowsPerCommit = 20_000;

    private readonly SqliteConnection _write;
    private readonly SqliteConnection _read;
    private readonly Lock _writeGate = new();
    private readonly Lock _readGate = new();
    private readonly Statement _addFile, _addDirectory, _addSkipped, _getFile;
    private readonly Dictionary<int, SourceRoot> _roots = [];
    private SqliteTransaction? _transaction;
    private int _rows;

    private SourceManifest(string file)
    {
        _write = Database.Open(file);
        Database.Execute(_write, """
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS roots(id INTEGER PRIMARY KEY, kind INTEGER NOT NULL, label TEXT NOT NULL, base TEXT NOT NULL,
                include TEXT, selected INTEGER NOT NULL, totals TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS files(id INTEGER PRIMARY KEY, root INTEGER NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL,
                mtime INTEGER NOT NULL, ctime INTEGER NOT NULL, attrs INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS dirs(id INTEGER PRIMARY KEY, root INTEGER NOT NULL, path TEXT NOT NULL,
                mtime INTEGER NOT NULL, ctime INTEGER NOT NULL, attrs INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS skipped(id INTEGER PRIMARY KEY, root INTEGER NOT NULL, path TEXT NOT NULL,
                isdir INTEGER NOT NULL, size INTEGER NOT NULL, reason INTEGER NOT NULL);
            """);
        _read = Database.Open(file);
        _addFile = new Statement(_write, "INSERT INTO files(root,path,size,mtime,ctime,attrs) VALUES($r,$p,$s,$m,$c,$a)", "$r", "$p", "$s", "$m", "$c", "$a");
        _addDirectory = new Statement(_write, "INSERT INTO dirs(root,path,mtime,ctime,attrs) VALUES($r,$p,$m,$c,$a)", "$r", "$p", "$m", "$c", "$a");
        _addSkipped = new Statement(_write, "INSERT INTO skipped(root,path,isdir,size,reason) VALUES($r,$p,$d,$s,$w)", "$r", "$p", "$d", "$s", "$w");
        _getFile = new Statement(_read, "SELECT id,root,path,size,mtime,ctime,attrs FROM files WHERE id=$i", "$i");
        LoadRoots();
    }

    public static SourceManifest Create(string file)
    {
        Database.Delete(file);
        return new SourceManifest(file);
    }

    public static SourceManifest Open(string file) => new(file);

    public static void Delete(string file) => Database.Delete(file);

    public IReadOnlyList<SourceRoot> Roots
    {
        get { lock (_writeGate) return [.. _roots.Values.OrderBy(r => r.Id)]; }
    }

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
            command.Run(Begin(), key, value);
            Commit();
        }
    }

    // ---- Remplissage pendant l'analyse ----

    public void SaveRoot(SourceRoot root)
    {
        lock (_writeGate)
        {
            using var command = new Statement(_write, """
                INSERT INTO roots(id,kind,label,base,include,selected,totals) VALUES($i,$k,$l,$b,$n,$s,$t)
                ON CONFLICT(id) DO UPDATE SET kind=excluded.kind,label=excluded.label,base=excluded.base,include=excluded.include,
                    selected=excluded.selected,totals=excluded.totals
                """, "$i", "$k", "$l", "$b", "$n", "$s", "$t");
            command.Run(Begin(), root.Id, (int)root.Kind, root.Label, root.BasePath,
                root.Include is null ? null : JsonSerializer.Serialize(root.Include), root.Selected ? 1 : 0, JsonSerializer.Serialize(root.Totals));
            Commit();
            _roots[root.Id] = root;
        }
    }

    /// <summary>Retire un ensemble et tout ce qui lui appartient (dossier ajouté puis enlevé, nouvelle analyse).</summary>
    public void RemoveRoot(int rootId)
    {
        lock (_writeGate)
        {
            foreach (string table in new[] { "files", "dirs", "skipped" })
            {
                using var delete = new Statement(_write, $"DELETE FROM {table} WHERE root=$r", "$r");
                delete.Run(Begin(), rootId);
            }
            using var root = new Statement(_write, "DELETE FROM roots WHERE id=$r", "$r");
            root.Run(Begin(), rootId);
            Commit();
            _roots.Remove(rootId);
        }
    }

    public void AddFile(int rootId, string relativePath, long size, long lastWriteTime, long creationTime, uint attributes)
    {
        lock (_writeGate)
        {
            _addFile.Run(Begin(), rootId, relativePath, size, lastWriteTime, creationTime, (long)attributes);
            CommitWhenLarge();
        }
    }

    public void AddDirectory(int rootId, string relativePath, long lastWriteTime, long creationTime, uint attributes)
    {
        lock (_writeGate)
        {
            _addDirectory.Run(Begin(), rootId, relativePath, lastWriteTime, creationTime, (long)attributes);
            CommitWhenLarge();
        }
    }

    public void AddSkipped(int rootId, string relativePath, bool isDirectory, long size, Reason reason)
    {
        lock (_writeGate)
        {
            _addSkipped.Run(Begin(), rootId, relativePath, isDirectory ? 1 : 0, size, (int)reason);
            CommitWhenLarge();
        }
    }

    /// <summary>Précise, pour tout ce qu'un ensemble a laissé de côté parce que proposé à part, s'il est copié avec un autre ou s'il n'a pas été coché.</summary>
    /// <param name="reasonOf">Raison à donner pour un chemin de cet ensemble.</param>
    public void ExplainCovered(int rootId, Func<string, Reason> reasonOf)
    {
        Flush();
        var changes = new List<(long Id, Reason Reason)>();
        lock (_readGate)
        {
            using var query = new Statement(_read, $"SELECT id,path,reason FROM skipped WHERE root=$r AND reason IN ({(int)Reason.CoveredElsewhere},{(int)Reason.NotChosen})", "$r");
            using var row = query.Read(rootId);
            while (row.Read())
                if (reasonOf(row.GetString(1)) is var reason && (int)reason != row.GetInt32(2)) changes.Add((row.GetInt64(0), reason));
        }
        lock (_writeGate)
        {
            using var update = new Statement(_write, "UPDATE skipped SET reason=$w WHERE id=$i", "$w", "$i");
            foreach (var (id, reason) in changes) update.Run(Begin(), (int)reason, id);
            Commit();
        }
    }

    /// <summary>Rend visibles les ajouts en attente.</summary>
    public void Flush()
    {
        lock (_writeGate) Commit();
    }

    // ---- Lecture ----

    /// <summary>Fichier demandé par le nouveau PC, uniquement s'il fait partie des éléments cochés.</summary>
    public (ManifestFile File, SourceRoot Root)? FindSelected(long id)
    {
        ManifestFile file;
        lock (_readGate)
        {
            using var reader = _getFile.Read(id);
            if (!reader.Read()) return null;
            file = ReadFile(reader);
        }
        lock (_writeGate)
            return _roots.TryGetValue(file.RootId, out var root) && root.Selected ? (file, root) : null;
    }

    public List<ManifestFile> SelectedFilesAfter(long id, int count) =>
        Page("SELECT id,root,path,size,mtime,ctime,attrs FROM files WHERE id>$i AND root IN (SELECT id FROM roots WHERE selected=1) ORDER BY id LIMIT $n", id, count, ReadFile);

    public List<ManifestDirectory> SelectedDirectoriesAfter(long id, int count) =>
        Page("SELECT id,root,path,mtime,ctime,attrs FROM dirs WHERE id>$i AND root IN (SELECT id FROM roots WHERE selected=1) ORDER BY id LIMIT $n", id, count,
            r => new ManifestDirectory(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), (uint)r.GetInt64(5)));

    public List<SkippedItem> SelectedSkippedAfter(long id, int count) =>
        Page("SELECT id,root,path,isdir,size,reason FROM skipped WHERE id>$i AND root IN (SELECT id FROM roots WHERE selected=1) ORDER BY id LIMIT $n", id, count,
            r => new SkippedItem(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3) != 0, r.GetInt64(4), (Reason)r.GetInt32(5)));

    /// <summary>Contenu de la liste envoyée, pour que le nouveau PC vérifie n'avoir rien manqué.</summary>
    public (long Directories, long Skipped, long Files, long Bytes) CountSelected()
    {
        const string chosen = "root IN (SELECT id FROM roots WHERE selected=1)";
        lock (_readGate)
        {
            using var query = new Statement(_read, $"""
                SELECT (SELECT COUNT(*) FROM dirs WHERE {chosen}), (SELECT COUNT(*) FROM skipped WHERE {chosen}),
                       (SELECT COUNT(*) FROM files WHERE {chosen}), (SELECT IFNULL(SUM(size),0) FROM files WHERE {chosen})
                """);
            using var reader = query.Read();
            reader.Read();
            return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }
    }

    private List<T> Page<T>(string sql, long id, int count, Func<SqliteDataReader, T> map)
    {
        lock (_readGate)
        {
            using var query = new Statement(_read, sql, "$i", "$n");
            using var reader = query.Read(id, count);
            var rows = new List<T>(Math.Min(count, 4096));
            while (reader.Read()) rows.Add(map(reader));
            return rows;
        }
    }

    private static ManifestFile ReadFile(SqliteDataReader r) =>
        new(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), (uint)r.GetInt64(6));

    private void LoadRoots()
    {
        using var query = new Statement(_read, "SELECT id,kind,label,base,include,selected,totals FROM roots");
        using var r = query.Read();
        while (r.Read())
        {
            var root = new SourceRoot
            {
                Id = r.GetInt32(0),
                Kind = (RootKind)r.GetInt32(1),
                Label = r.GetString(2),
                BasePath = r.GetString(3),
                Include = r.IsDBNull(4) ? null : JsonSerializer.Deserialize<string[]>(r.GetString(4)),
                Selected = r.GetInt32(5) != 0,
                Totals = JsonSerializer.Deserialize<ScanTotals>(r.GetString(6))!,
            };
            _roots[root.Id] = root;
        }
    }

    private SqliteTransaction Begin() => _transaction ??= _write.BeginTransaction();

    private void CommitWhenLarge()
    {
        if (++_rows >= RowsPerCommit) Commit();
    }

    private void Commit()
    {
        _transaction?.Commit();
        _transaction?.Dispose();
        _transaction = null;
        _rows = 0;
    }

    public void Dispose()
    {
        lock (_writeGate)
        {
            Commit();
            _addFile.Dispose();
            _addDirectory.Dispose();
            _addSkipped.Dispose();
            _write.Dispose();
        }
        lock (_readGate)
        {
            _getFile.Dispose();
            _read.Dispose();
        }
    }
}
