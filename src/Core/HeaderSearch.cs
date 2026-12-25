using System.Text;

namespace NzbLeecher.Core;

/// <summary>
/// Finds a post by reading the headers of its groups around the posting date. The smallest group comes first, and each
/// group is sampled before it is read in full: a hit moves the search to its neighbourhood.
/// </summary>
public sealed class HeaderSearch(ServerSettings server, SpeedMeter meter)
{
    private const int Chunk = 5000, Near = 40;
    private static readonly int[] Order = [0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15];
    private long _read;
    private HeaderPool? _pool;

    public TimeSpan Before { get; init; } = TimeSpan.FromHours(6);
    public TimeSpan After { get; init; } = TimeSpan.FromHours(6);
    /// <summary>How much further back to look. Links often carry the date of the announcement, not of the upload.</summary>
    public TimeSpan FurtherBack { get; init; }
    public double MaxMissingPercent { get; init; } = 1;
    public int MaxMissingFiles { get; init; } = 1;
    /// <summary>What is being done, and the share of the headers read (0 to 1).</summary>
    public Action<string, double>? Progress { get; init; }
    /// <summary>Connections in use right now.</summary>
    public int OpenConnections => _pool?.OpenConnections ?? 0;
    /// <summary>Failed requests, for diagnosis.</summary>
    public Action<string>? Log { get; init; }
    public long HeadersRead => Interlocked.Read(ref _read);
    public long HeadersInRange { get; private set; }
    /// <summary>Blocks the server did not deliver in three attempts.</summary>
    public int FailedChunks { get; private set; }

    /// <summary>Null when nothing was found.</summary>
    public async Task<FoundPost?> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        if (request.Groups.Count == 0) throw new InvalidOperationException("the link names no newsgroup");
        if (request.Date is not { } date) throw new InvalidOperationException("the link has no date");
        var from = date - Before;
        var to = date + After + (request.ExactTime ? TimeSpan.Zero : TimeSpan.FromDays(1));

        Progress?.Invoke("Connecting", 0);
        await using var pool = _pool = new HeaderPool(server, meter, Log, ct);
        {
            Progress?.Invoke("Looking up the date", 0);
            var ranges = (await Task.WhenAll(request.Groups.Select(async group =>
            {
                var size = await pool.UseAsync(async c => await c.GroupAsync(group, ct) ? c.Bounds : (First: 1L, Last: 0L), ct);
                if (size.Last < size.First) return [];
                var dates = FurtherBack > TimeSpan.Zero ? new[] { from - FurtherBack, from, to } : [from, to];
                var at = await Task.WhenAll(dates.Select(d => pool.BoundAsync(group, size.First, size.Last, d, ct)));
                var parts = new List<(string Group, long First, long Last)> { (group, at[^2].Low, at[^1].High) };
                if (at.Length == 3) parts.Add((group, at[0].Low, at[1].Low - 1));
                return parts;
            }))).SelectMany(r => r).Where(r => r.Last > r.First).ToList();
            if (ranges.Count == 0) throw new IOException("the server has none of the groups at that date");

            var post = new FoundPost(server.Host);
            HeadersInRange = ranges.Sum(r => r.Last - r.First + 1);
            long before = 0;
            string current = "";
            while (ranges.Count > 0)
            {   // smallest range first, but finish the group in which a part was found
                var r = ranges.OrderBy(r => post.Files > 0 && r.Group == current ? 0 : 1).ThenBy(r => r.Last - r.First).First();
                ranges.Remove(r);
                current = r.Group;
                await ScanAsync(r.Group, r.First, r.Last, request.Header, post, server.Connections, done => Progress?.Invoke(r.Group, Math.Min(1, (before + done) / (double)HeadersInRange)), ct);
                if (GoodEnough(post)) break;
                before += r.Last - r.First + 1;
            }
            return post.Files > 0 ? post : null;
        }
    }

    private bool GoodEnough(FoundPost p) => p.Files > 0 && p.MissingFiles <= MaxMissingFiles && p.MissingPercent <= MaxMissingPercent;

    private async Task ScanAsync(string group, long first, long last, string header, FoundPost post, int workers, Action<long> progress, CancellationToken ct)
    {
        int chunks = (int)((last - first) / Chunk) + 1;
        var taken = new bool[chunks];
        var hits = new SortedSet<int>();
        int order = 0, position = 0, finished = 0, nearRunning = 0;
        bool stop = false;
        var sync = new object();
        string needle = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(header)); // lines are searched as Latin-1

        (int Index, bool Near)? Next()
        {
            for (int d = 1; d <= Near && hits.Count > 0; d++)
                foreach (int h in hits)
                {
                    if (h - d >= 0 && !taken[h - d]) return (h - d, true);
                    if (h + d < chunks && !taken[h + d]) return (h + d, true);
                }
            for (; order < Order.Length; order++, position = 0)
                for (; position * Order.Length + Order[order] < chunks; position++)
                    if (!taken[position * Order.Length + Order[order]]) return (position * Order.Length + Order[order], false);
            return null;
        }

        async Task Work()
        {
            while (true)
            {
                int index; bool near;
                lock (sync)
                {
                    if (stop || Next() is not { } next) return;
                    (index, near) = next;
                    // Everything around the hits is read: stop unless too much is still missing.
                    if (!near && hits.Count > 0 && nearRunning == 0 && GoodEnough(post)) { stop = true; return; }
                    taken[index] = true;
                    if (near) nearRunning++;
                }
                List<string>? lines = null;
                try
                {
                    long a = first + (long)index * Chunk, z = Math.Min(last, a + Chunk - 1);
                    lines = await _pool!.UseAsync(async c => await c.GroupAsync(group, ct) ? Matches(await c.OverviewAsync(a, z, ct), needle) : throw new IOException("group is gone"), ct, 6);
                }
                catch (IOException) { }
                lock (sync)
                {
                    if (near) nearRunning--;
                    finished++;
                    if (lines is null) FailedChunks++;
                    bool any = false;
                    foreach (string l in lines ?? []) any |= AddLine(post, l, header, group);
                    if (any) { hits.Add(index); post.Count(); if (post.Complete) stop = true; }
                    progress((long)finished * Chunk);
                }
            }
        }
        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(Work, ct)));
    }

    private List<string> Matches(Memory<byte> data, string needle)
    {
        string text = Encoding.Latin1.GetString(data.Span);
        Interlocked.Add(ref _read, data.Span.Count((byte)'\n'));
        var found = new List<string>();
        for (int at = 0; (at = text.IndexOf(needle, at, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            int start = text.LastIndexOf('\n', at) + 1, end = text.IndexOf('\n', at);
            if (end < 0) end = text.Length;
            found.Add(Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(text[start..end].TrimEnd('\r'))));
            at = end;
        }
        return found;
    }

    private static bool AddLine(FoundPost post, string line, string header, string group)
    {
        var f = line.Split('\t');
        if (f.Length < 7) return false;
        string subject = System.Net.WebUtility.HtmlDecode(f[1]);
        if (!subject.Contains(header, StringComparison.OrdinalIgnoreCase)) return false;
        post.Add(subject, f[2], HeaderPool.ParseDate(f[3]) ?? default, f[4].Trim('<', '>', ' '), long.TryParse(f[6], out long b) ? b : 0, group);
        return true;
    }
}
