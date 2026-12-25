using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace NzbLeecher.Core;

/// <summary>Queue on disk. It may lag behind the files by a moment but never claims an article that is not written.</summary>
public sealed class QueueStore : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _lock = new();

    public QueueStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Run("""
            PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;
            CREATE TABLE IF NOT EXISTS jobs(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, folder TEXT NOT NULL,
              nzb TEXT NOT NULL, password BLOB, paused INTEGER NOT NULL, finished INTEGER NOT NULL,
              stage INTEGER NOT NULL DEFAULT 0, message TEXT NOT NULL DEFAULT '', repaired INTEGER NOT NULL DEFAULT 0, pos INTEGER NOT NULL DEFAULT 0, nzbpath TEXT NOT NULL DEFAULT '');
            CREATE TABLE IF NOT EXISTS files(job INTEGER NOT NULL REFERENCES jobs(id) ON DELETE CASCADE, idx INTEGER NOT NULL,
              name TEXT NOT NULL, deferred INTEGER NOT NULL, finished INTEGER NOT NULL, path TEXT, md5 BLOB, segments BLOB NOT NULL,
              PRIMARY KEY(job, idx)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS history(id INTEGER PRIMARY KEY, name TEXT NOT NULL, folder TEXT NOT NULL, size INTEGER NOT NULL, files INTEGER NOT NULL, pars INTEGER NOT NULL,
              poster TEXT NOT NULL, grp TEXT NOT NULL, posted INTEGER NOT NULL, finished INTEGER NOT NULL, ids BLOB NOT NULL, file TEXT NOT NULL);
            """);
        if ((long)Scalar("SELECT COUNT(*) FROM pragma_table_info('jobs') WHERE name='nzbpath'")! == 0) // queue from version 0.2
            Run("ALTER TABLE jobs ADD COLUMN nzbpath TEXT NOT NULL DEFAULT ''");
    }

    public void Add(NzbJob job)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            Run("INSERT INTO jobs(name,folder,nzb,password,paused,nzbpath,finished) VALUES($a,$b,$c,$d,$e,$f,0)",
                job.Name, job.Folder, job.SourceXml, Protect(job.Password), job.Paused, job.NzbPath);
            job.Id = (long)Scalar("SELECT last_insert_rowid()")!;
            foreach (var f in job.Files) SaveFile(job, f);
            tx.Commit();
        }
    }

    public void Save(NzbJob job, IEnumerable<NzbFile> files)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            Run("UPDATE jobs SET password=$a,paused=$b,finished=$c,stage=$d,message=$e,repaired=$f WHERE id=$g",
                Protect(job.Password), job.Paused, job.DownloadFinished, (int)job.Stage, job.Message, job.Repaired, job.Id);
            foreach (var f in files) SaveFile(job, f);
            tx.Commit();
        }
    }

    public void SaveOrder(IReadOnlyList<NzbJob> jobs)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            for (int i = 0; i < jobs.Count; i++) Run("UPDATE jobs SET pos=$a WHERE id=$b", i, jobs[i].Id);
            tx.Commit();
        }
    }

    public void Remove(NzbJob job) { lock (_lock) Run("DELETE FROM jobs WHERE id=$a", job.Id); }

    // ---- history: finished downloads, with the id of their job ----

    public void AddHistory(HistoryItem h) { lock (_lock) Insert(h); }
    private void Insert(HistoryItem h) => Run("INSERT OR REPLACE INTO history VALUES($a,$b,$c,$d,$e,$f,$g,$h,$i,$j,$k,$l)", h.Id, h.Name, h.Folder, h.Size, h.Files, h.Pars, h.Poster, h.Group,
        Unix(h.Posted), Unix(h.Finished), System.Runtime.InteropServices.MemoryMarshal.AsBytes<ulong>(h.Ids).ToArray(), h.File);
    private static long Unix(DateTime d) => (long)(DateTime.SpecifyKind(d, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds;

    /// <summary>Newest first.</summary>
    public List<HistoryItem> LoadHistory()
    {
        lock (_lock)
        {
            var list = new List<HistoryItem>();
            using var c = Command("SELECT * FROM history ORDER BY finished DESC, id DESC");
            using var r = c.ExecuteReader();
            while (r.Read())
                list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt32(4), r.GetInt32(5), r.GetString(6), r.GetString(7),
                    DateTime.UnixEpoch.AddSeconds(r.GetInt64(8)), DateTime.UnixEpoch.AddSeconds(r.GetInt64(9)), System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>((byte[])r[10]).ToArray(), r.GetString(11)));
            return list;
        }
    }

    public void RemoveHistory(IEnumerable<long> ids)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            foreach (long id in ids) Run("DELETE FROM history WHERE id=$a", id);
            tx.Commit();
        }
    }

    /// <summary>Rewrites the file: deleted rows, also those of old queue entries, otherwise stay readable in its free space.</summary>
    public void ClearHistory() { lock (_lock) { Run("DELETE FROM history"); Run("VACUUM"); Run("PRAGMA wal_checkpoint(TRUNCATE)"); } }

    /// <summary>
    /// Before the engine loads the queue: finished downloads leave it, only their history entry stays. Loading the NZBs of hundreds
    /// of finished downloads at every start would take long and need much memory.
    /// </summary>
    public void MoveFinished()
    {
        lock (_lock)
        {
            var done = new List<HistoryItem>();
            using (var c = Command("SELECT id,name,folder,nzb FROM jobs WHERE stage=$a AND id NOT IN (SELECT id FROM history)", (int)JobStage.Done))
            using (var r = c.ExecuteReader())
                while (r.Read())
                    done.Add(HistoryItem.From(new NzbJob { Id = r.GetInt64(0), Name = r.GetString(1), Folder = r.GetString(2), Files = NzbParser.Parse(r.GetString(3), "x").Files }, DateTime.UtcNow));
            using var tx = _db.BeginTransaction();
            done.ForEach(Insert);
            Run("DELETE FROM jobs WHERE stage=$a", (int)JobStage.Done);
            tx.Commit();
        }
    }

    public List<NzbJob> Load()
    {
        lock (_lock)
        {
            var jobs = new List<NzbJob>();
            using (var c = Command("SELECT id,name,folder,nzb,password,paused,finished,stage,message,repaired,nzbpath FROM jobs ORDER BY pos, id"))
            using (var r = c.ExecuteReader())
                while (r.Read())
                {
                    var parsed = NzbParser.Parse(r.GetString(3), "x");
                    jobs.Add(new NzbJob
                    {
                        Id = r.GetInt64(0), Name = r.GetString(1), Folder = r.GetString(2), Files = parsed.Files, SourceXml = parsed.SourceXml,
                        Password = r.IsDBNull(4) ? null : Unprotect((byte[])r[4]), Paused = r.GetBoolean(5), DownloadFinished = r.GetBoolean(6),
                        Stage = (JobStage)r.GetInt32(7), Message = r.GetString(8), Repaired = r.GetBoolean(9), NzbPath = r.GetString(10),
                    });
                }
            foreach (var job in jobs)
            {
                using var c = Command("SELECT idx,name,deferred,finished,path,md5,segments FROM files WHERE job=$a", job.Id);
                using var r = c.ExecuteReader();
                while (r.Read())
                {
                    var f = job.Files[r.GetInt32(0)];
                    f.Name = r.GetString(1); f.Deferred = r.GetBoolean(2); f.Finished = r.GetBoolean(3);
                    f.FinalPath = r.IsDBNull(4) ? null : r.GetString(4);
                    f.Md5 = r.IsDBNull(5) ? null : (byte[])r[5];
                    Unpack((byte[])r[6], f.Segments);
                }
            }
            return jobs;
        }
    }

    private void SaveFile(NzbJob job, NzbFile f) => Run("INSERT OR REPLACE INTO files VALUES($a,$b,$c,$d,$e,$f,$g,$h)",
        job.Id, f.Index, f.Name, f.Deferred, f.Finished, f.FinalPath, f.Md5, Pack(f.Segments));

    // 13 bytes per article: state, offset, length.
    private static byte[] Pack(Segment[] segments)
    {
        var ms = new MemoryStream(segments.Length * 13);
        using var w = new BinaryWriter(ms);
        foreach (var s in segments)
        {
            var state = s.State == SegmentState.Leased ? SegmentState.Pending : s.State;
            w.Write((byte)state); w.Write(s.Offset); w.Write(s.Length);
        }
        w.Flush();
        return ms.ToArray();
    }

    private static void Unpack(byte[] data, Segment[] segments)
    {
        if (data.Length != segments.Length * 13) return; // does not match the NZB: download again
        using var r = new BinaryReader(new MemoryStream(data));
        foreach (var s in segments) { s.State = (SegmentState)r.ReadByte(); s.Offset = r.ReadInt64(); s.Length = r.ReadInt32(); }
    }

    private static byte[]? Protect(string? s) => s is null ? null : ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser);
    private static string? Unprotect(byte[] b)
    {
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(b, null, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return null; }
    }

    private SqliteCommand Command(string sql, params object?[] args)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        for (int i = 0; i < args.Length; i++) c.Parameters.AddWithValue("$" + (char)('a' + i), args[i] ?? DBNull.Value);
        return c;
    }
    private void Run(string sql, params object?[] args) { using var c = Command(sql, args); c.ExecuteNonQuery(); }
    private object? Scalar(string sql) { using var c = Command(sql); return c.ExecuteScalar(); }
    public void Dispose() { lock (_lock) _db.Dispose(); }
}
