using Microsoft.Data.Sqlite;

namespace NzbLeecher.Core;

public sealed class NewsGroup
{
    public required string Name { get; init; }
    public long Articles { get; set; }
    public bool Subscribed { get; set; }
}

/// <summary>The groups of the server and the subscriptions.</summary>
public sealed class GroupList : IDisposable
{
    private readonly SqliteConnection _db;
    private Dictionary<string, NewsGroup> _groups = [];

    public GroupList(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Run("PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS groups(name TEXT PRIMARY KEY, articles INTEGER NOT NULL, subscribed INTEGER NOT NULL) WITHOUT ROWID;");
        using var c = _db.CreateCommand();
        c.CommandText = "SELECT name,articles,subscribed FROM groups";
        using var r = c.ExecuteReader();
        while (r.Read()) _groups[r.GetString(0)] = new NewsGroup { Name = r.GetString(0), Articles = r.GetInt64(1), Subscribed = r.GetBoolean(2) };
    }

    public IReadOnlyCollection<NewsGroup> All => _groups.Values;
    public List<NewsGroup> Subscribed => [.. _groups.Values.Where(g => g.Subscribed).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Takes over a new list. Subscribed groups stay, even when the server no longer names them.</summary>
    public void Replace(IEnumerable<(string Name, long Articles)> list)
    {
        var fresh = new Dictionary<string, NewsGroup>();
        foreach (var (name, articles) in list) fresh[name] = new NewsGroup { Name = name, Articles = articles, Subscribed = _groups.GetValueOrDefault(name)?.Subscribed ?? false };
        foreach (var g in _groups.Values.Where(g => g.Subscribed)) fresh.TryAdd(g.Name, g);
        using var tx = _db.BeginTransaction();
        Run("DELETE FROM groups");
        foreach (var g in fresh.Values) Save(g);
        tx.Commit();
        _groups = fresh;
    }

    public void Subscribe(IEnumerable<string> names, bool on)
    {
        using var tx = _db.BeginTransaction();
        foreach (string name in names)
        {
            if (!_groups.TryGetValue(name, out var g)) { if (!on) continue; _groups[name] = g = new NewsGroup { Name = name }; }
            g.Subscribed = on;
            Save(g);
        }
        tx.Commit();
    }

    private void Save(NewsGroup g) => Run("INSERT OR REPLACE INTO groups VALUES($a,$b,$c)", g.Name, g.Articles, g.Subscribed);
    private void Run(string sql, params object[] args)
    {
        using var c = _db.CreateCommand();
        c.CommandText = sql;
        for (int i = 0; i < args.Length; i++) c.Parameters.AddWithValue("$" + (char)('a' + i), args[i]);
        c.ExecuteNonQuery();
    }
    public void Dispose() => _db.Dispose();
}
