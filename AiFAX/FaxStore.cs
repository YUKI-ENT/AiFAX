using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace AiFAX;

public record Entry(string Key, string Path, long Ticks);

public sealed class FaxStore : IDisposable
{
    public const string Filename = "AiFAX.sqlite3";
    readonly SqliteConnection db;

    public FaxStore(string folder)
    {
        Directory.CreateDirectory(folder);
        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(folder, Filename), Pooling = false, DefaultTimeout = 5
        }.ToString());
        try
        {
            db.Open();
            using var init = Command("""
                PRAGMA secure_delete = ON;
                CREATE TABLE IF NOT EXISTS fax (
                    id TEXT PRIMARY KEY, is_read INTEGER NOT NULL, sender TEXT, subject TEXT,
                    priority TEXT, body TEXT, ink TEXT NOT NULL, marks TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS inbox (
                    id TEXT PRIMARY KEY, folder TEXT NOT NULL COLLATE NOCASE,
                    path TEXT NOT NULL, ticks INTEGER NOT NULL, tiff BLOB NOT NULL
                );
                CREATE INDEX IF NOT EXISTS by_folder ON inbox(folder,ticks DESC);
                CREATE INDEX IF NOT EXISTS inbox_path ON inbox(path COLLATE NOCASE);
                CREATE TABLE IF NOT EXISTS source_alias (
                    observed TEXT PRIMARY KEY, id TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS source_id ON source_alias(id);
                CREATE TABLE IF NOT EXISTS auto_send (
                    session TEXT NOT NULL, id TEXT NOT NULL, state TEXT NOT NULL,
                    PRIMARY KEY(session,id)
                );
                CREATE INDEX IF NOT EXISTS pending ON auto_send(session,state);
                CREATE TABLE IF NOT EXISTS migrations (name TEXT PRIMARY KEY);
                """);
            init.ExecuteNonQuery();
            using var check = Command("SELECT 1 FROM migrations WHERE name='json'");
            if (check.ExecuteScalar() == null)
            {
                using var tx = db.BeginTransaction();
                foreach (var path in Storage.Records(folder))
                {
                    var key = Path.GetFileName(path);
                    Save(key, Fax.Load<Fax>(key, folder), tx);
                }
                using var mark = Command("INSERT OR IGNORE INTO migrations VALUES('json')", tx);
                mark.ExecuteNonQuery();
                tx.Commit();
            }
        }
        catch { db.Dispose(); throw; }
    }

    SqliteCommand Command(string sql, SqliteTransaction? tx = null)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        return cmd;
    }

    public Fax Load(string id)
    {
        using var cmd = Command("SELECT is_read,sender,subject,priority,body,ink,marks FROM fax WHERE id=$id");
        cmd.Parameters.AddWithValue("$id", id);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return new();
        return new Fax
        {
            Read = row.GetBoolean(0),
            Analysis = row.IsDBNull(1) ? null : new(row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4)),
            Ink = JsonSerializer.Deserialize<Dictionary<int,List<List<Point>>>>(row.GetString(5)) ?? [],
            Marks = JsonSerializer.Deserialize<Dictionary<int,List<Mark>>>(row.GetString(6)) ?? []
        };
    }

    public void Save(string id, Fax fax, SqliteTransaction? tx = null)
    {
        using var cmd = Command("INSERT OR REPLACE INTO fax VALUES($id,$read,$sender,$subject,$priority,$text,$ink,$marks)", tx);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$read", fax.Read);
        cmd.Parameters.AddWithValue("$sender", (object?)fax.Analysis?.Sender ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$subject", (object?)fax.Analysis?.Subject ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$priority", (object?)fax.Analysis?.Priority ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$text", (object?)fax.Analysis?.Text ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ink", JsonSerializer.Serialize(fax.Ink));
        cmd.Parameters.AddWithValue("$marks", JsonSerializer.Serialize(fax.Marks));
        cmd.ExecuteNonQuery();
    }

    public List<Entry> Entries(string folder)
    {
        using var cmd = Command("SELECT id,path,ticks FROM inbox WHERE folder=$folder ORDER BY ticks DESC,path");
        cmd.Parameters.AddWithValue("$folder", Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
        using var reader = cmd.ExecuteReader();
        List<Entry> entries = [];
        while (reader.Read()) entries.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        return entries;
    }

    public byte[] Bytes(string id)
    {
        using var cmd = Command("SELECT tiff FROM inbox WHERE id=$id");
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as byte[] ?? throw new IOException("控えが見つかりません。更新してください。");
    }

    bool Backup(Entry entry, byte[] bytes, SqliteTransaction? tx = null)
    {
        using var cmd = Command("INSERT OR IGNORE INTO inbox VALUES($id,$dir,$path,$ticks,$bytes)", tx);
        cmd.Parameters.AddWithValue("$id", entry.Key);
        cmd.Parameters.AddWithValue("$dir", Path.GetDirectoryName(entry.Path));
        cmd.Parameters.AddWithValue("$path", entry.Path);
        cmd.Parameters.AddWithValue("$ticks", entry.Ticks);
        cmd.Parameters.AddWithValue("$bytes", bytes);
        return cmd.ExecuteNonQuery() == 1;
    }

    public void ExcludeExisting(string folder, string session)
    {
        var entries = Mailbox.Files(folder).ToArray();
        using var tx = db.BeginTransaction();
        foreach (var entry in entries) Schedule(entry.Key, session, "excluded", tx);
        tx.Commit();
    }

    void Schedule(string id, string session, string state, SqliteTransaction tx)
    {
        using var cmd = Command("INSERT OR IGNORE INTO auto_send VALUES($session,$id,$state)", tx);
        cmd.Parameters.AddWithValue("$session", session);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$state", state);
        cmd.ExecuteNonQuery();
    }

    public string? Claim(string session)
    {
        if (session.Length == 0) return null;
        // Claim once, including across restarts. Timeouts may already have incurred charges.
        using var cmd = Command("""
            UPDATE auto_send SET state='attempted' WHERE rowid=(
                SELECT a.rowid FROM auto_send a JOIN inbox i ON i.id=a.id
                LEFT JOIN fax f ON f.id=a.id
                WHERE a.session=$session AND a.state='queued' AND f.body IS NULL
                ORDER BY i.ticks LIMIT 1
            ) RETURNING id
            """);
        cmd.Parameters.AddWithValue("$session", session);
        return cmd.ExecuteScalar() as string;
    }

    public Dictionary<string,string> States(string session)
    {
        using var cmd = Command("SELECT id,state FROM auto_send WHERE session=$session AND state!='excluded'");
        cmd.Parameters.AddWithValue("$session", session);
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<string,string>();
        while (reader.Read()) result.Add(reader.GetString(0), reader.GetString(1));
        return result;
    }

    // Keep the original id (and its send state) when the server changes only metadata.
    Dictionary<string,string> KnownSources(string folder)
    {
        using var cmd = Command("""
            SELECT a.observed, i.id FROM source_alias a JOIN inbox i ON i.id=a.id
            WHERE i.folder=$folder
            """);
        cmd.Parameters.AddWithValue("$folder", Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
        using var reader = cmd.ExecuteReader();
        var known = new Dictionary<string,string>();
        while (reader.Read()) known[reader.GetString(0)] = reader.GetString(1);
        return known;
    }

    public bool Matches(string id, string observed)
    {
        if (id == observed) return true;
        using var cmd = Command("SELECT 1 FROM source_alias WHERE observed=$observed AND id=$id");
        cmd.Parameters.AddWithValue("$observed", observed);
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() != null;
    }

    string? MatchContents(Entry entry, byte[] bytes, SqliteTransaction tx)
    {
        using var cmd = Command("""
            SELECT id FROM inbox WHERE path=$path COLLATE NOCASE AND tiff=$bytes LIMIT 1
            """, tx);
        cmd.Parameters.AddWithValue("$path", entry.Path);
        cmd.Parameters.AddWithValue("$bytes", bytes);
        if (cmd.ExecuteScalar() is not string id) return null;
        using var alias = Command("INSERT OR REPLACE INTO source_alias VALUES($observed,$id)", tx);
        alias.Parameters.AddWithValue("$observed", entry.Key);
        alias.Parameters.AddWithValue("$id", id);
        alias.ExecuteNonQuery();
        return id;
    }

    public string? Capture(string folder, CancellationToken token, HashSet<string>? shared = null, string session = "")
    {
        var existing = Entries(folder);
        var known = KnownSources(folder);
        foreach (var item in existing) known[item.Key] = item.Key;
        var paths = existing.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? error = null;
        foreach (var entry in Mailbox.Files(folder))
        {
            token.ThrowIfCancellationRequested();
            if (known.TryGetValue(entry.Key, out var original))
            {
                shared?.Add(original);
                continue;
            }
            try
            {
                using var input = File.Open(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (Mailbox.Key(new FileInfo(entry.Path)) != entry.Key || input.Length == 0) continue;
                using var buffer = new MemoryStream();
                input.CopyTo(buffer);
                if (buffer.Length != input.Length || Mailbox.Key(new FileInfo(entry.Path)) != entry.Key)
                    throw new IOException("読み込み中にファイルが変化しました。");
                buffer.Position = 0;
                using var image = Image.FromStream(buffer, false, true);
                if (image.RawFormat.Guid != System.Drawing.Imaging.ImageFormat.Tiff.Guid) throw new InvalidDataException("TIFF 形式ではありません。");
                token.ThrowIfCancellationRequested();
                var bytes = buffer.ToArray();
                using var tx = db.BeginTransaction();
                string? same = paths.Contains(entry.Path) ? MatchContents(entry, bytes, tx) : null;
                if (same == null && Backup(entry, bytes, tx) && session.Length > 0)
                    Schedule(entry.Key, session, "queued", tx);
                tx.Commit();
                shared?.Add(same ?? entry.Key);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                error = $"取り込み再試行待ち  {Path.GetFileName(entry.Path)}  {ex.Message}";
            }
        }
        return error;
    }

    public void Remove(string id, Entry? target = null, byte[]? restored = null)
    {
        using var tx = db.BeginTransaction();
        using var cmd = Command("DELETE FROM source_alias WHERE id=$id; DELETE FROM auto_send WHERE id=$id; DELETE FROM inbox WHERE id=$id;", tx);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
        if (target == null) cmd.CommandText = "DELETE FROM fax WHERE id=$id";
        else
        {
            cmd.CommandText = "UPDATE OR REPLACE fax SET id=$next WHERE id=$id";
            cmd.Parameters.AddWithValue("$next", target.Key);
            if (restored != null) Backup(target, restored, tx);
        }
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public int Count()
    {
        using var cmd = Command("SELECT COUNT(*) FROM (SELECT id FROM fax UNION SELECT id FROM inbox)");
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public int CopyTo(string destination)
    {
        if (Storage.Same(destination, Path.GetDirectoryName(db.DataSource)!)) return Count();
        using var other = new FaxStore(destination);
        using var attach = Command("ATTACH DATABASE $file AS dest");
        attach.Parameters.AddWithValue("$file", Path.Combine(destination, Filename));
        attach.ExecuteNonQuery();
        int before = other.Count();
        using var tx = db.BeginTransaction();
        using var copy = Command("""
            INSERT OR IGNORE INTO dest.fax SELECT * FROM main.fax;
            INSERT OR IGNORE INTO dest.inbox SELECT * FROM main.inbox;
            INSERT OR IGNORE INTO dest.source_alias SELECT * FROM main.source_alias;
            """, tx);
        copy.ExecuteNonQuery();
        tx.Commit();
        using var detach = Command("DETACH DATABASE dest");
        detach.ExecuteNonQuery();
        return Count() + before - other.Count();
    }

    public void Dispose() => db.Dispose();
}
