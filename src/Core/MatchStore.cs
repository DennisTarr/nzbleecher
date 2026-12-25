using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace NzbLeecher.Core;

public enum MatchState { New, Added, Had, Failed, Ignored }

/// <summary>A post found by a saved search.</summary>
public sealed class SearchMatch
{
    public string Search = "", Key = "", Name = "", Poster = "", Group = "", Engine = "";
    public MatchState State;
    public DateTime Posted, Found;
    public long Size;
    public int Files, Tries;
    internal string[] Links = [];
    internal SiteResult? Result;

    public static SearchMatch From(SavedSearch search, SiteResult r) => new()
    { Search = search.Id, Key = search.KeyOf(r), Name = search.NameOf(r), Poster = r.Poster, Group = r.Group, Engine = r.Engine, Posted = r.Date, Found = DateTime.UtcNow, Size = r.Size, Files = r.Files, Links = [.. r.Nzbs], Result = r };

    /// <summary>What is needed to get the NZB. Null after a restart when the engine gave no addresses.</summary>
    public SiteResult? ToResult() => Result ?? (Links.Length > 0 ? new("", Name, Poster, Posted, Size, Files, null, Group, Engine, Links) : null);
}

/// <summary>Everything the saved searches found, so no post is reported or downloaded twice.</summary>
public sealed class MatchStore : IDisposable
{
    private readonly SqliteConnection _db;

    public MatchStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Run("""
            PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA secure_delete=ON;
            CREATE TABLE IF NOT EXISTS matches(search TEXT NOT NULL, key TEXT NOT NULL, state INTEGER NOT NULL, name TEXT NOT NULL, poster TEXT NOT NULL, grp TEXT NOT NULL,
              engine TEXT NOT NULL, posted INTEGER NOT NULL, found INTEGER NOT NULL, size INTEGER NOT NULL, files INTEGER NOT NULL, tries INTEGER NOT NULL, links BLOB,
              PRIMARY KEY(search, key)) WITHOUT ROWID;
            """);
    }

    public HashSet<string> Keys(string search)
    {
        using var c = Command("SELECT key FROM matches WHERE search=$a", search);
        using var r = c.ExecuteReader();
        var keys = new HashSet<string>();
        while (r.Read()) keys.Add(r.GetString(0));
        return keys;
    }

    // The addresses of Newznab indexers contain the key of the user, so they are encrypted.
    public void Save(SearchMatch m) => Run("INSERT OR REPLACE INTO matches VALUES($a,$b,$c,$d,$e,$f,$g,$h,$i,$j,$k,$l,$m)", m.Search, m.Key, (int)m.State, m.Name, m.Poster, m.Group, m.Engine,
        Unix(m.Posted), Unix(m.Found), m.Size, m.Files, m.Tries, m.Links.Length == 0 ? null : ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(m.Links), null, DataProtectionScope.CurrentUser));

    /// <summary>All but the ignored ones, newest first.</summary>
    public List<SearchMatch> Load()
    {
        using var c = Command("SELECT * FROM matches WHERE state<>$a ORDER BY found DESC, posted DESC", (int)MatchState.Ignored);
        using var r = c.ExecuteReader();
        var list = new List<SearchMatch>();
        while (r.Read())
        {
            string[] links = [];
            try { if (!r.IsDBNull(12)) links = JsonSerializer.Deserialize<string[]>(ProtectedData.Unprotect((byte[])r[12], null, DataProtectionScope.CurrentUser)) ?? []; }
            catch (Exception e) when (e is CryptographicException or JsonException) { }
            list.Add(new()
            {
                Search = r.GetString(0), Key = r.GetString(1), State = (MatchState)r.GetInt32(2), Name = r.GetString(3), Poster = r.GetString(4), Group = r.GetString(5), Engine = r.GetString(6),
                Posted = DateTime.UnixEpoch.AddSeconds(r.GetInt64(7)), Found = DateTime.UnixEpoch.AddSeconds(r.GetInt64(8)), Size = r.GetInt64(9), Files = r.GetInt32(10), Tries = r.GetInt32(11), Links = links,
            });
        }
        return list;
    }

    /// <summary>Takes matches off the list. Only the hash stays, so they are not found again.</summary>
    public void Ignore(IEnumerable<SearchMatch> matches)
    {
        using (var tx = _db.BeginTransaction())
        {
            foreach (var m in matches)
                Run("UPDATE matches SET state=$c, name='', poster='', grp='', engine='', size=0, files=0, links=NULL WHERE search=$a AND key=$b", m.Search, m.Key, (int)MatchState.Ignored);
            tx.Commit();
        }
        Run("PRAGMA wal_checkpoint(TRUNCATE)");
    }

    public void Forget(string search) => Run("DELETE FROM matches WHERE search=$a", search);

    /// <summary>Ignored posts older than this cannot be found again.</summary>
    public void Prune(string search, DateTime before) => Run("DELETE FROM matches WHERE search=$a AND state=$b AND posted<$c", search, (int)MatchState.Ignored, Unix(before));

    private static long Unix(DateTime d) => (long)(DateTime.SpecifyKind(d, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds;
    private SqliteCommand Command(string sql, params object?[] args)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        for (int i = 0; i < args.Length; i++) c.Parameters.AddWithValue("$" + (char)('a' + i), args[i] ?? DBNull.Value);
        return c;
    }
    private void Run(string sql, params object?[] args) { using var c = Command(sql, args); c.ExecuteNonQuery(); }
    public void Dispose() => _db.Dispose();
}
