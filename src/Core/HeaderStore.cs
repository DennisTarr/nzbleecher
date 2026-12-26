using System.Text;
using Microsoft.Data.Sqlite;

namespace NzbLeecher.Core;

/// <summary>A post in the list: files that belong together, or a topic with its messages.</summary>
public sealed class PostSet
{
    public long Id;
    public string Name = "", Poster = "";
    public DateTime Date;
    /// <summary>Files here, and files according to the subjects (0 = not stated).</summary>
    public int Files, FilesTotal;
    public long Have, Parts, Bytes;
    public bool Text, New;
    /// <summary>One file of a larger pack that is usable by itself, like a picture or a book.</summary>
    public bool StandsAlone;
    public double Complete => Parts == 0 ? 0 : (double)Have / Parts * (FilesTotal > Files && !StandsAlone ? (double)Files / FilesTotal : 1);
}

public sealed record PostFileRow(long Id, string Subject, string Poster, DateTime Date, int Have, int Parts, long Bytes, bool Text);

/// <summary>The headers of one group in their own database. Articles are stored combined to files.</summary>
public sealed class HeaderStore : IDisposable
{
    private readonly SqliteConnection _db;
    /// <summary>Also store obfuscated single articles (HeaderLine.Junk).</summary>
    public bool KeepJunk { get; init; }

    public HeaderStore(string folder, string group)
    {
        Directory.CreateDirectory(folder);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = PathOf(folder, group), Pooling = false, DefaultTimeout = 60 }.ToString());
        _db.Open();
        Run("""
            PRAGMA auto_vacuum=INCREMENTAL; PRAGMA journal_mode=WAL; PRAGMA synchronous=OFF; PRAGMA cache_size=-262144;
            CREATE TABLE IF NOT EXISTS meta(name TEXT PRIMARY KEY, value INTEGER NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS sets(id INTEGER PRIMARY KEY, name TEXT NOT NULL, poster TEXT NOT NULL, date INTEGER NOT NULL, files INTEGER NOT NULL,
              filestotal INTEGER NOT NULL, have INTEGER NOT NULL, parts INTEGER NOT NULL, bytes INTEGER NOT NULL, text INTEGER NOT NULL, batch INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS files(id INTEGER PRIMARY KEY, setid INTEGER NOT NULL, subject TEXT NOT NULL, poster TEXT NOT NULL, date INTEGER NOT NULL,
              have INTEGER NOT NULL, parts INTEGER NOT NULL, bytes INTEGER NOT NULL, text INTEGER NOT NULL, segments BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS files_set ON files(setid);
            """);
        if ((long)Scalar("PRAGMA user_version")! < Rules) Regroup();
    }

    /// <summary>Raise this when HeaderLine combines files to posts differently: stored headers are then combined again.</summary>
    private const int Rules = 2;

    private void Regroup()
    {
        using var tx = _db.BeginTransaction(); // takes the write lock, so a second opener waits here
        if ((long)Scalar("PRAGMA user_version")! >= Rules) return;
        var sets = new Dictionary<long, (SetData Data, long Batch)>();
        var moved = new List<(long File, long Set)>();
        using (var c = Prepare("SELECT f.id,f.setid,f.subject,f.poster,f.date,f.have,f.parts,f.bytes,f.text,s.batch FROM files f JOIN sets s ON s.id=f.setid", 0))
        using (var r = c.ExecuteReader())
            while (r.Read())
            {
                long bytes = r.GetInt64(7), date = r.GetInt64(4);
                var h = HeaderLine.Create(r.GetString(2), r.GetString(3), DateTime.UnixEpoch.AddSeconds(date), "", bytes);
                if (h.SetKey != r.GetInt64(1)) moved.Add((r.GetInt64(0), h.SetKey));
                var (d, batch) = sets.TryGetValue(h.SetKey, out var known) ? known : (new SetData { First = h }, 0L);
                d.Date = Math.Max(d.Date, date); d.Files++; d.Have += r.GetInt64(5); d.Parts += r.GetInt64(6); d.Bytes += bytes; d.Total = Math.Max(d.Total, h.Files);
                sets[h.SetKey] = (d, Math.Max(batch, r.GetInt64(9)));
            }
        using var move = Prepare("UPDATE files SET setid=$b WHERE id=$a", 2);
        foreach (var (file, set) in moved) Execute(move, file, set);
        Run("DELETE FROM sets");
        using var insert = Prepare("INSERT INTO sets VALUES($a,$b,$c,$d,$e,$f,$g,$h,$i,$j,$k)", 11);
        foreach (var (id, (s, batch)) in sets) Execute(insert, id, s.First.SetName, s.First.Poster, s.Date, s.Files, s.Total, s.Have, s.Parts, s.Bytes, s.First.Text ? 1 : 0, batch);
        Run("PRAGMA user_version=" + Rules);
        tx.Commit();
    }

    public static string PathOf(string folder, string group) => Path.Combine(folder, NzbParser.SafeName(group, "group") + ".db");
    public static bool Exists(string folder, string group) => File.Exists(PathOf(folder, group));

    /// <summary>Range of article numbers that was read from a server. Empty when low is above high.</summary>
    public (long Low, long High)? Range(string host) => Meta("low " + host) is { } low && Meta("high " + host) is { } high ? (low, high) : null;
    public void SetRange(string host, long low, long high) { SetMeta("low " + host, low); SetMeta("high " + host, high); }
    /// <summary>What comes in after this call counts as new.</summary>
    public void BeginBatch() => SetMeta("batch", Batch + 1);
    private long Batch => Meta("batch") ?? 0;
    public DateTime? Newest => Scalar("SELECT MAX(date) FROM sets") is long t ? DateTime.UnixEpoch.AddSeconds(t) : null;
    public (long Posts, long New) Count() => ((long)Scalar("SELECT COUNT(*) FROM sets")!, (long)Scalar("SELECT COUNT(*) FROM sets WHERE batch=" + Math.Max(1, Batch))!);

    private sealed class FileData { public HeaderLine First = null!; public readonly Dictionary<int, (long Bytes, string Id)> Segments = []; }
    private sealed class SetData { public HeaderLine First = null!; public long Date, Files, Have, Parts, Bytes; public int Total; }

    /// <summary>Adds headers together with the range they complete, in one step. Known articles are skipped.</summary>
    public void Add(IEnumerable<HeaderLine> lines, string host, long low, long high)
    {
        var files = new Dictionary<long, FileData>();
        foreach (var h in lines)
        {
            if (h.Part == 0 || (h.Junk && !KeepJunk) || h.Id.Length > 250) continue;
            if (!files.TryGetValue(h.FileKey, out var f)) files[h.FileKey] = f = new FileData { First = h };
            else if (h.Part == 1) f.First = h;
            f.Segments.TryAdd(h.Part, (h.Bytes, h.Id));
        }

        long batch = Math.Max(1, Batch);
        var sets = new Dictionary<long, SetData>();
        using var tx = _db.BeginTransaction();
        using var find = Prepare("SELECT segments,setid,parts FROM files WHERE id=$a", 1);
        using var insert = Prepare("INSERT INTO files VALUES($a,$b,$c,$d,$e,$f,$g,$h,$i,$j)", 10);
        using var update = Prepare("UPDATE files SET have=have+$b,bytes=bytes+$c,segments=$d WHERE id=$a", 4);
        foreach (var (key, f) in files)
        {
            var h = f.First;
            long setId = h.SetKey, date = Unix(h.Date), newFile = 0, newParts = 0;
            byte[]? old = null;
            find.Parameters[0].Value = key;
            using (var r = find.ExecuteReader()) if (r.Read()) { old = (byte[])r[0]; setId = r.GetInt64(1); }
            if (old is not null) foreach (var s in Unpack(old)) f.Segments.Remove(s.Number);
            if (f.Segments.Count == 0) continue;
            long bytes = f.Segments.Values.Sum(s => s.Bytes);
            var packed = Pack(old, f.Segments);
            if (old is null) { newFile = 1; newParts = h.Parts; Execute(insert, key, setId, h.Subject, h.Poster, date, f.Segments.Count, h.Parts, bytes, h.Text ? 1 : 0, packed); }
            else Execute(update, key, f.Segments.Count, bytes, packed);
            if (!sets.TryGetValue(setId, out var set)) sets[setId] = set = new SetData { First = h };
            set.Date = Math.Max(set.Date, date); set.Files += newFile; set.Have += f.Segments.Count; set.Parts += newParts; set.Bytes += bytes; set.Total = Math.Max(set.Total, h.Files);
        }
        using var upsert = Prepare("""
            INSERT INTO sets VALUES($a,$b,$c,$d,$e,$f,$g,$h,$i,$j,$k) ON CONFLICT(id) DO UPDATE SET date=MAX(date,excluded.date), files=files+excluded.files,
              filestotal=MAX(filestotal,excluded.filestotal), have=have+excluded.have, parts=parts+excluded.parts, bytes=bytes+excluded.bytes, batch=excluded.batch
            """, 11);
        foreach (var (id, s) in sets) Execute(upsert, id, s.First.SetName, s.First.Poster, s.Date, s.Files, s.Total, s.Have, s.Parts, s.Bytes, s.First.Text ? 1 : 0, batch);
        SetRange(host, low, high);
        tx.Commit();
    }

    public List<PostSet> LoadSets(int limit = 1_000_000)
    {
        long batch = Math.Max(1, Batch);
        var list = new List<PostSet>();
        // Sorting in the database is slow, so the dates decide which posts are too old for the list, and sorting happens here.
        bool all = (long)Scalar("SELECT COUNT(*) FROM sets")! <= limit;
        var posters = new Dictionary<string, string>();
        using var c = Prepare("SELECT id,name,poster,date,files,filestotal,have,parts,bytes,text,batch FROM sets" + (all ? "" : $" WHERE date>={OldestOf(limit)}"), 0);
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            string poster = r.GetString(2);
            if (!posters.TryGetValue(poster, out var same)) posters[poster] = same = poster; // one copy per name
            list.Add(new PostSet
            {
                Id = r.GetInt64(0), Name = r.GetString(1), Poster = same, Date = DateTime.UnixEpoch.AddSeconds(r.GetInt64(3)), Files = r.GetInt32(4), FilesTotal = r.GetInt32(5),
                Have = r.GetInt64(6), Parts = r.GetInt64(7), Bytes = r.GetInt64(8), Text = r.GetBoolean(9), New = r.GetInt64(10) == batch,
            });
        }
        r.Close();
        var alone = new HashSet<long>();
        using (var single = Prepare("SELECT s.id,f.subject FROM sets s CROSS JOIN files f ON f.setid=s.id WHERE s.files=1 AND s.filestotal>1", 0))
        using (var q = single.ExecuteReader())
            while (q.Read()) if (!HeaderLine.IsVolume(q.GetString(1))) alone.Add(q.GetInt64(0));
        if (alone.Count > 0) foreach (var p in list) p.StandsAlone = alone.Contains(p.Id);
        list.Sort((a, b) => b.Date.CompareTo(a.Date));
        if (list.Count > limit) list.RemoveRange(limit, list.Count - limit);
        return list;
    }

    /// <summary>Date of the last post that still belongs to the newest ones.</summary>
    private long OldestOf(int count)
    {
        var dates = new List<long>();
        using (var c = Prepare("SELECT date FROM sets", 0)) using (var r = c.ExecuteReader()) while (r.Read()) dates.Add(r.GetInt64(0));
        dates.Sort();
        return dates[Math.Max(0, dates.Count - count)];
    }

    public List<PostFileRow> LoadFiles(long setId)
    {
        var list = new List<PostFileRow>();
        using var c = Prepare("SELECT id,subject,poster,date,have,parts,bytes,text FROM files WHERE setid=$a", 1);
        c.Parameters[0].Value = setId;
        using var r = c.ExecuteReader();
        while (r.Read()) list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), DateTime.UnixEpoch.AddSeconds(r.GetInt64(3)), r.GetInt32(4), r.GetInt32(5), r.GetInt64(6), r.GetBoolean(7)));
        return [.. list.OrderBy(f => f.Text ? f.Date.Ticks : 0).ThenBy(f => f.Subject, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The post as NZB content: all its files, or only the given ones.</summary>
    public FoundPost Collect(long setId, string group, IReadOnlySet<long>? onlyFiles = null)
    {
        var post = new FoundPost(group);
        using var c = Prepare("SELECT id,subject,poster,date,parts,segments FROM files WHERE setid=$a", 1);
        c.Parameters[0].Value = setId;
        using var r = c.ExecuteReader();
        while (r.Read())
            if (onlyFiles is null || onlyFiles.Contains(r.GetInt64(0)))
                foreach (var s in Unpack((byte[])r[5])) post.Add(FoundPost.WithPart(r.GetString(1), s.Number, r.GetInt32(4)), r.GetString(2), DateTime.UnixEpoch.AddSeconds(r.GetInt64(3)), s.Id, s.Bytes, group);
        post.Count();
        return post;
    }

    /// <summary>The articles of a file in their order.</summary>
    public List<string> Articles(long fileId)
    {
        using var c = Prepare("SELECT segments FROM files WHERE id=$a", 1);
        c.Parameters[0].Value = fileId;
        return c.ExecuteScalar() is byte[] b ? Unpack(b).OrderBy(s => s.Number).Select(s => s.Id).ToList() : [];
    }

    public int DeleteOlder(DateTime limit)
    {
        using var tx = _db.BeginTransaction();
        Run("DELETE FROM files WHERE setid IN (SELECT id FROM sets WHERE date<" + Unix(limit) + ")");
        int n = Run("DELETE FROM sets WHERE date<" + Unix(limit));
        tx.Commit();
        if (n > 0) Shrink();
        return n;
    }

    public void DeleteSets(IEnumerable<long> ids)
    {
        using var tx = _db.BeginTransaction();
        foreach (long id in ids) Run($"DELETE FROM files WHERE setid={id}; DELETE FROM sets WHERE id={id}");
        tx.Commit();
    }

    /// <summary>Empties the group. The next update starts from scratch.</summary>
    public void DeleteAll()
    {
        using (var tx = _db.BeginTransaction()) { Run("DELETE FROM files; DELETE FROM sets; DELETE FROM meta"); tx.Commit(); }
        Shrink();
    }

    private void Shrink()
    {
        using (var c = Prepare("PRAGMA incremental_vacuum", 0)) using (var r = c.ExecuteReader()) while (r.Read()) { }
        Run("PRAGMA wal_checkpoint(TRUNCATE)");
    }

    // An article: number and size as variable length numbers, length of the id, id.
    private static byte[] Pack(byte[]? old, Dictionary<int, (long Bytes, string Id)> segments)
    {
        var ms = new MemoryStream((old?.Length ?? 0) + segments.Count * 48);
        if (old is not null) ms.Write(old);
        using var w = new BinaryWriter(ms);
        foreach (var (number, s) in segments)
        {
            var id = Encoding.UTF8.GetBytes(s.Id);
            w.Write7BitEncodedInt(number); w.Write7BitEncodedInt64(s.Bytes); w.Write7BitEncodedInt(id.Length); w.Write(id);
        }
        w.Flush();
        return ms.ToArray();
    }

    private static IEnumerable<(int Number, long Bytes, string Id)> Unpack(byte[] data)
    {
        using var r = new BinaryReader(new MemoryStream(data));
        while (r.BaseStream.Position < data.Length)
        {
            int number = r.Read7BitEncodedInt();
            long bytes = r.Read7BitEncodedInt64();
            yield return (number, bytes, Encoding.UTF8.GetString(r.ReadBytes(r.Read7BitEncodedInt())));
        }
    }

    private static long Unix(DateTime d) => (long)(DateTime.SpecifyKind(d, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds;
    private long? Meta(string name) { using var c = Prepare("SELECT value FROM meta WHERE name=$a", 1); c.Parameters[0].Value = name; return c.ExecuteScalar() as long?; }
    private void SetMeta(string name, long value) { using var c = Prepare("INSERT OR REPLACE INTO meta VALUES($a,$b)", 2); Execute(c, name, value); }
    private SqliteCommand Prepare(string sql, int parameters)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        for (int i = 0; i < parameters; i++) c.Parameters.Add(new SqliteParameter("$" + (char)('a' + i), null));
        return c;
    }
    private static void Execute(SqliteCommand c, params object[] values) { for (int i = 0; i < values.Length; i++) c.Parameters[i].Value = values[i]; c.ExecuteNonQuery(); }
    private int Run(string sql) { using var c = Prepare(sql, 0); return c.ExecuteNonQuery(); }
    private object? Scalar(string sql) { using var c = Prepare(sql, 0); return c.ExecuteScalar() is var v and not DBNull ? v : null; }
    public void Dispose() => _db.Dispose();
}
