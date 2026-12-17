using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace AiFAX;

public record Entry(string Key, string Path, long Ticks);

// Keep observations across polls, without opening the TIFF or blocking other receipts.
public sealed class ReceiptDelay(TimeProvider clock)
{
    Dictionary<string, long> firstSeen = new();

    internal void Observe(IEnumerable<Entry> pending)
    {
        // Entry.Key changes with the path, size or last write time. Drop vanished versions.
        var now = clock.GetTimestamp();
        firstSeen = pending.ToDictionary(e => e.Key, e => firstSeen.GetValueOrDefault(e.Key, now));
    }

    internal bool Ready(string key) => clock.GetElapsedTime(firstSeen[key]) >= TimeSpan.FromSeconds(10);
}

public sealed partial class FaxStore : IDisposable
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
                CREATE TABLE IF NOT EXISTS contacts (
                    number TEXT NOT NULL, name TEXT NOT NULL, category TEXT NOT NULL, automatic INTEGER NOT NULL,
                    PRIMARY KEY(number,name)
                );
                CREATE TABLE IF NOT EXISTS facility (id INTEGER PRIMARY KEY, data TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS fax (
                    id TEXT PRIMARY KEY, is_read INTEGER NOT NULL, sender TEXT, subject TEXT,
                    priority TEXT, body TEXT, ink TEXT NOT NULL, marks TEXT NOT NULL,
                    left_turns TEXT NOT NULL DEFAULT '{}'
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
                CREATE TABLE IF NOT EXISTS inbox_version (
                    prior TEXT PRIMARY KEY, current TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS version_current ON inbox_version(current);
                CREATE TABLE IF NOT EXISTS auto_send (
                    session TEXT NOT NULL, id TEXT NOT NULL, state TEXT NOT NULL,
                    PRIMARY KEY(session,id)
                );
                CREATE INDEX IF NOT EXISTS pending ON auto_send(session,state);
                CREATE TABLE IF NOT EXISTS migrations (name TEXT PRIMARY KEY);
                """);
            init.ExecuteNonQuery();
            UpgradeContacts();
            const string column = "SELECT 1 FROM pragma_table_info('fax') WHERE name='left_turns'";
            using var rotation = Command(column);
            if (rotation.ExecuteScalar() == null)
            {
                using var tx = db.BeginTransaction();
                using var checkAgain = Command(column, tx);
                if (checkAgain.ExecuteScalar() == null)
                {
                    using var upgrade = Command("ALTER TABLE fax ADD COLUMN left_turns TEXT NOT NULL DEFAULT '{}'", tx);
                    upgrade.ExecuteNonQuery();
                }
                tx.Commit();
            }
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
        using var cmd = Command("SELECT is_read,sender,subject,priority,body,ink,marks,left_turns FROM fax WHERE id=$id");
        cmd.Parameters.AddWithValue("$id", id);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return new();
        return new Fax
        {
            Read = row.GetBoolean(0),
            IdentifiedTitle = row.IsDBNull(4) && !row.IsDBNull(2) ? row.GetString(2) : null,
            IdentifiedSender = row.IsDBNull(4) && !row.IsDBNull(1) ? row.GetString(1) : null,
            Analysis = row.IsDBNull(4) ? null : new(row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4)),
            Ink = JsonSerializer.Deserialize<Dictionary<int,List<List<Point>>>>(row.GetString(5)) ?? [],
            Marks = JsonSerializer.Deserialize<Dictionary<int,List<Mark>>>(row.GetString(6)) ?? [],
            LeftTurns = JsonSerializer.Deserialize<Dictionary<int,int>>(row.GetString(7)) ?? []
        };
    }

    public void Save(string id, Fax fax, SqliteTransaction? tx = null)
    {
        using var cmd = Command("INSERT OR REPLACE INTO fax VALUES($id,$read,$sender,$subject,$priority,$text,$ink,$marks,$turns)", tx);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$read", fax.Read);
        cmd.Parameters.AddWithValue("$sender", (object?)fax.Sender ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$subject", (object?)fax.Subject ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$priority", (object?)fax.Analysis?.Priority ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$text", (object?)fax.Analysis?.Text ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ink", JsonSerializer.Serialize(fax.Ink));
        cmd.Parameters.AddWithValue("$marks", JsonSerializer.Serialize(fax.Marks));
        cmd.Parameters.AddWithValue("$turns", JsonSerializer.Serialize(fax.LeftTurns));
        cmd.ExecuteNonQuery();
    }

    public List<Entry> Entries(string folder) => Entries(folder, false);

    public HashSet<string> UnreadInbox(string folder, HashSet<string> present)
    {
        using var cmd = Command("""
            SELECT i.id FROM inbox i LEFT JOIN fax f ON f.id=i.id
            WHERE i.folder=$folder AND COALESCE(f.is_read,0)=0
            AND i.id NOT IN (SELECT prior FROM inbox_version)
            """);
        cmd.Parameters.AddWithValue("$folder", Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
        using var reader = cmd.ExecuteReader();
        HashSet<string> unread = [];
        while (reader.Read())
        {
            string id = reader.GetString(0);
            if (present.Contains(id)) unread.Add(id);
        }
        return unread;
    }

    List<Entry> Entries(string folder, bool includeVersions)
    {
        using var cmd = Command("""
            SELECT id,path,ticks FROM inbox WHERE folder=$folder
            AND ($all OR id NOT IN (SELECT prior FROM inbox_version))
            ORDER BY ticks DESC,path
            """);
        cmd.Parameters.AddWithValue("$all", includeVersions);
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

    // Older sessions already excluded existing files when settings were saved.
    public static string NewSession() => "baseline-" + Guid.NewGuid().ToString("N");

    void ExcludeExisting(List<Entry> entries, string session)
    {
        if (!session.StartsWith("baseline-", StringComparison.Ordinal)) return;
        using var check = Command("SELECT 1 FROM migrations WHERE name=$session");
        check.Parameters.AddWithValue("$session", session);
        if (check.ExecuteScalar() != null) return;
        using var tx = db.BeginTransaction();
        using var mark = Command("INSERT OR IGNORE INTO migrations VALUES($session)", tx);
        mark.Parameters.AddWithValue("$session", session);
        if (mark.ExecuteNonQuery() == 1)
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

    public string? Claim(string session, bool senderOnly = false)
    {
        if (session.Length == 0) return null;
        // Claim once, including across restarts. Timeouts may already have incurred charges.
        using var cmd = Command("""
            UPDATE auto_send SET state='attempted' WHERE rowid=(
                SELECT a.rowid FROM auto_send a JOIN inbox i ON i.id=a.id
                LEFT JOIN fax f ON f.id=a.id
                WHERE a.session=$session AND a.state='queued' AND f.body IS NULL
                AND ($senderOnly=0 OR f.sender IS NULL)
                AND i.id NOT IN (SELECT prior FROM inbox_version)
                ORDER BY i.ticks LIMIT 1
            ) RETURNING id
            """);
        cmd.Parameters.AddWithValue("$senderOnly", senderOnly);
        cmd.Parameters.AddWithValue("$session", session);
        AddressBook? book = null;
        while (cmd.ExecuteScalar() is string id)
        {
            if (!senderOnly) return id;
            book ??= LoadBook();
            if (book.Known(FaxOrigin.Parse(InboxPath(id))) == null) return id;
            using var skip = Command("UPDATE auto_send SET state='excluded' WHERE session=$session AND id=$id");
            skip.Parameters.AddWithValue("$session", session);
            skip.Parameters.AddWithValue("$id", id);
            skip.ExecuteNonQuery();
        }
        return null;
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

    static byte[]? ReadSnapshot(Entry entry)
    {
        byte[] bytes;
        using (var input = File.Open(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            long length = input.Length;
            if (length == 0 || Mailbox.Key(new FileInfo(entry.Path)) != entry.Key) return null;
            if (length > Array.MaxLength) throw new InvalidDataException("TIFF が大きすぎます。");
            bytes = new byte[length];
            input.ReadExactly(bytes);
            if (input.Length != length) throw new IOException("読み込み中にサイズが変化しました。");
        }
        if (Mailbox.Key(new FileInfo(entry.Path)) != entry.Key)
            throw new IOException("読み込み中にファイルが変化しました。");
        return bytes;
    }

    public string? Capture(string folder, CancellationToken token, HashSet<string>? shared = null, string session = "", bool reconcile = true, string senderSession = "", ReceiptDelay? delay = null)
    {
        var existing = Entries(folder, true);
        var known = KnownSources(folder);
        foreach (var item in existing) known[item.Key] = item.Key;
        var hidden = new HashSet<string>();
        using (var versions = Command("SELECT prior FROM inbox_version"))
        using (var reader = versions.ExecuteReader())
            while (reader.Read()) hidden.Add(reader.GetString(0));
        var paths = existing.ToLookup(e => e.Path, StringComparer.OrdinalIgnoreCase);
        var files = Mailbox.Files(folder, skipTemporary: true).ToList();
        token.ThrowIfCancellationRequested();
        delay?.Observe(files.Where(e => !known.ContainsKey(e.Key)));
        ExcludeExisting(files, senderSession);
        ExcludeExisting(files, session);
        var livePaths = files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byTime = existing.Where(e => !hidden.Contains(e.Key)).ToLookup(e => e.Ticks);
        var liveTimes = files.ToLookup(e => e.Ticks);
        string? error = null;
        foreach (var entry in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string? id = known.GetValueOrDefault(entry.Key);
                bool isNew = id == null;
                if (id == null)
                {
                    if (delay != null && !delay.Ready(entry.Key))
                    {
                        foreach (var prior in paths[entry.Path])
                            if (!hidden.Contains(prior.Key)) shared?.Add(prior.Key);
                        continue;
                    }
                    var bytes = ReadSnapshot(entry);
                    if (bytes == null) continue;
                    using var buffer = new MemoryStream(bytes, writable: false);
                    using var image = Image.FromStream(buffer, false, true);
                    if (image.RawFormat.Guid != System.Drawing.Imaging.ImageFormat.Tiff.Guid) throw new InvalidDataException("TIFF 形式ではありません。");
                    token.ThrowIfCancellationRequested();
                    using var tx = db.BeginTransaction();
                    string? same = paths.Contains(entry.Path) ? MatchContents(entry, bytes, tx) : null;
                    if (same == null && Backup(entry, bytes, tx))
                    {
                        if (senderSession.Length > 0) Schedule(entry.Key, senderSession, "queued", tx);
                        if (session.Length > 0) Schedule(entry.Key, session, "queued", tx);
                    }
                    tx.Commit();
                    id = same ?? entry.Key;
                }
                if (hidden.Contains(id))
                {
                    // A previously superseded file is present again in its own right.
                    using var show = Command("DELETE FROM inbox_version WHERE prior=$id");
                    show.Parameters.AddWithValue("$id", id);
                    show.ExecuteNonQuery();
                }
                shared?.Add(id);
                if (!isNew && !reconcile) continue;
                var candidates = paths[entry.Path].Where(e => !hidden.Contains(e.Key));
                if (isNew && !paths.Contains(entry.Path) && liveTimes[entry.Ticks].Count() == 1)
                {
                    var renamed = byTime[entry.Ticks].Where(e => !livePaths.Contains(e.Path)).ToArray();
                    if (renamed.Length == 1) candidates = candidates.Append(renamed[0]);
                }
                GroupVersions(id, entry, candidates);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                error = $"取り込み再試行待ち  {Path.GetFileName(entry.Path)}  {ex.Message}";
            }
        }
        return error;
    }

    // A receiver can close a readable TIFF, then finish its directory or append pages.
    // Keep intermediate bytes until the user deletes or archives the completed fax.
    void GroupVersions(string id, Entry current, IEnumerable<Entry> candidates)
    {
        byte[]? final = null;
        foreach (var old in candidates)
        {
            if (old.Key == id) continue;
            final ??= Bytes(id);
            var prior = Bytes(old.Key);
            if (!prior.AsSpan().SequenceEqual(final) &&
                (current.Ticks < old.Ticks || current.Ticks - old.Ticks > TimeSpan.TicksPerMinute * 2 ||
                 !Storage.Same(old.Path, current.Path) || !SamePages(prior, final))) continue;
            using var tx = db.BeginTransaction();
            using var group = Command("""
                DELETE FROM inbox_version WHERE prior=$id;
                UPDATE inbox_version SET current=$id WHERE current=$old;
                INSERT OR REPLACE INTO inbox_version VALUES($old,$id);
                INSERT OR IGNORE INTO fax SELECT $id,is_read,sender,subject,priority,body,ink,marks,left_turns FROM fax WHERE id=$old;
                UPDATE auto_send SET state=(SELECT a.state FROM auto_send a WHERE a.id=$old AND a.session=auto_send.session)
                WHERE id=$id AND state='queued' AND session IN (SELECT session FROM auto_send WHERE id=$old);
                """, tx);
            group.Parameters.AddWithValue("$id", id);
            group.Parameters.AddWithValue("$old", old.Key);
            group.ExecuteNonQuery();
            tx.Commit();
        }
    }

    static bool SamePages(byte[] prior, byte[] final)
    {
        using var a = new MemoryStream(prior);
        using var b = new MemoryStream(final);
        using var first = Image.FromStream(a);
        using var last = Image.FromStream(b);
        var dimension = System.Drawing.Imaging.FrameDimension.Page;
        int count = first.GetFrameCount(dimension);
        if (count > last.GetFrameCount(dimension)) return false;
        for (int i = 0; i < count; i++)
        {
            first.SelectActiveFrame(dimension, i);
            last.SelectActiveFrame(dimension, i);
            if (first.Size != last.Size) return false;
            using var x = new MemoryStream();
            using var y = new MemoryStream();
            using var left = new Bitmap(first);
            using var right = new Bitmap(last);
            left.Save(x, System.Drawing.Imaging.ImageFormat.Bmp);
            right.Save(y, System.Drawing.Imaging.ImageFormat.Bmp);
            if (!x.GetBuffer().AsSpan(0, (int)x.Length).SequenceEqual(y.GetBuffer().AsSpan(0, (int)y.Length))) return false;
        }
        return true;
    }

    public void Remove(string id, Entry? target = null, byte[]? restored = null)
    {
        using var tx = db.BeginTransaction();
        using var cmd = Command("""
            DELETE FROM fax WHERE id IN (SELECT prior FROM inbox_version WHERE current=$id);
            DELETE FROM source_alias WHERE id=$id OR id IN (SELECT prior FROM inbox_version WHERE current=$id);
            DELETE FROM auto_send WHERE id=$id OR id IN (SELECT prior FROM inbox_version WHERE current=$id);
            DELETE FROM inbox WHERE id=$id OR id IN (SELECT prior FROM inbox_version WHERE current=$id);
            DELETE FROM inbox_version WHERE current=$id OR prior=$id;
            """, tx);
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
            INSERT OR IGNORE INTO dest.inbox_version SELECT * FROM main.inbox_version;
            INSERT OR IGNORE INTO dest.contacts SELECT * FROM main.contacts;
            INSERT OR IGNORE INTO dest.facility SELECT * FROM main.facility;
            """, tx);
        copy.ExecuteNonQuery();
        tx.Commit();
        using var detach = Command("DETACH DATABASE dest");
        detach.ExecuteNonQuery();
        return Count() + before - other.Count();
    }

    public void Dispose() => db.Dispose();
}
