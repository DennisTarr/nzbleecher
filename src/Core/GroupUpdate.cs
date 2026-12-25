namespace NzbLeecher.Core;

public enum FetchKind { New, LastHeaders, Days, CatchUp }

/// <summary>Reads headers of a group into its store. What was stored stays valid when it is stopped at any point.</summary>
public sealed class GroupUpdate(ServerSettings server, SpeedMeter meter, HeaderStore store, string group)
{
    // Small blocks: the main server goes silent for up to a minute on blocks of 5000 in rarely read ranges.
    private const int Chunk = 1000, Save = 60_000, Attempts = 6;
    private long _done, _total;
    public Action<long, long>? Progress { get; init; }
    /// <summary>Failed requests and refused connections, for diagnosis.</summary>
    public Action<string>? Log { get; init; }
    /// <summary>Asked before a large download, with the number of headers.</summary>
    public Func<long, Task<bool>>? Confirm { get; init; }
    public long ConfirmAbove { get; init; } = 3_000_000;
    /// <summary>How many headers the first update of a group gets.</summary>
    public long FirstTime { get; init; } = 250_000;

    /// <summary>Returns the number of headers read.</summary>
    public async Task<long> RunAsync(FetchKind kind, long amount, CancellationToken ct)
    {
        await using var pool = new HeaderPool(server, meter, Log, ct);
        var size = await pool.UseAsync(async c => await c.GroupAsync(group, ct) ? c.Bounds : (First: -1L, Last: -1L), ct);
        if (size.Last < 0) throw new IOException($"{server.Host} does not have this group");
        if (kind == FetchKind.CatchUp) { store.SetRange(server.Host, size.Last + 1, size.Last); return 0; }
        if (size.Last < size.First) return 0;

        var known = store.Range(server.Host);
        if (known is { } k && k.High > size.Last) known = null; // the server counts differently now
        long start;
        if (kind == FetchKind.LastHeaders) start = size.Last - amount + 1;
        else if (kind == FetchKind.Days) start = (await pool.BoundAsync(group, size.First, size.Last, DateTime.UtcNow.AddDays(-amount), ct)).Low;
        else if (known is { } r) start = r.High + 1;
        else if (store.Newest is { } newest) start = (await pool.BoundAsync(group, size.First, size.Last, newest, ct)).Low; // first time on this server
        else start = size.Last - FirstTime + 1;
        start = Math.Max(start, size.First);

        // The stored range grows upwards from its end and downwards from its start. If the wish begins after it, start a new range.
        var (low, high) = known is { } x && start <= x.High + 1 ? x : (size.Last + 1, size.Last);
        _total = (size.Last - high) + Math.Max(0, low - start);
        if (_total == 0) return 0;
        if (_total > ConfirmAbove && Confirm is not null && !await Confirm(_total)) return 0;
        store.BeginBatch();
        if (size.Last > high) await ReadAsync(pool, high + 1, size.Last, true, (_, z) => (low, high = z), ct);
        if (start < low) await ReadAsync(pool, start, low - 1, false, (a, _) => (low = a, high), ct);
        return _done;
    }

    /// <summary>
    /// A range of headers that is being read. Single requests can hang while the same range is answered at once on
    /// another connection, so a late block is asked for again and the first answer counts.
    /// </summary>
    private sealed class Block(long from, long to)
    {
        private const int LateMs = 4000, MostRequests = 4;
        private long _lastBegin;
        private int _begun;
        public long From { get; } = from;
        public long To { get; } = to;
        public List<Task> Tasks { get; } = [];
        private volatile List<HeaderLine>? _answer;
        /// <summary>The first real reply of the server. Skipped or failed requests never set it.</summary>
        public List<HeaderLine>? Answer { get => _answer; set => _answer = value; }
        public void Begin() { Volatile.Write(ref _lastBegin, Environment.TickCount64); Interlocked.Increment(ref _begun); }
        public bool IsLate => Tasks.Count < MostRequests && Volatile.Read(ref _begun) >= Tasks.Count
            && Environment.TickCount64 - Volatile.Read(ref _lastBegin) > LateMs && _answer is null;
    }

    /// <summary>Requests run in parallel, storing happens in order, so the stored range never has holes.</summary>
    private async Task ReadAsync(HeaderPool pool, long first, long last, bool up, Func<long, long, (long, long)> range, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new Queue<Block>();
        var asked = new List<Task>();
        var lines = new List<HeaderLine>();
        long next = up ? first : last, a = 0, z = 0;
        bool More() => up ? next <= last : next >= first;
        void Ask(Block b)
        {
            var task = pool.UseAsync(async c =>
            {
                if (b.Answer is not null) return true; // answered while this one waited for a connection
                b.Begin();
                if (!await c.GroupAsync(group, stop.Token)) throw new IOException("the group is gone");
                b.Answer = HeaderLine.Parse((await c.OverviewAsync(b.From, b.To, stop.Token)).Span);
                return true;
            }, stop.Token, Attempts);
            b.Tasks.Add(task);
            asked.Add(task);
        }
        void Store()
        {
            if (a == 0) return;
            var (low, high) = range(a, z);
            store.Add(lines, server.Host, low, high);
            lines.Clear();
            a = 0;
        }
        try
        {
            while (More() || running.Count > 0)
            {
                while (More() && running.Count < server.Connections * 6)
                {
                    long from = up ? next : Math.Max(first, next - Chunk + 1), to = up ? Math.Min(last, next + Chunk - 1) : next;
                    var block = new Block(from, to);
                    Ask(block);
                    running.Enqueue(block);
                    next = up ? to + 1 : from - 1;
                }
                var job = running.Peek();
                while (job.Answer is null)
                {
                    if (job.Tasks.TrueForAll(x => x.IsCompleted) && job.Answer is null) { await Task.WhenAll(job.Tasks); throw new IOException("no answer for a block of headers"); }
                    foreach (var late in running.Where(b => b.IsLate)) Ask(late);
                    await Task.WhenAny(job.Tasks.Where(x => !x.IsCompleted).Append(Task.Delay(250, stop.Token)));
                    stop.Token.ThrowIfCancellationRequested();
                }
                lines.AddRange(job.Answer);
                running.Dequeue();
                asked.RemoveAll(x => x.IsCompleted);
                if (a == 0) (a, z) = (job.From, job.To); else (a, z) = (Math.Min(a, job.From), Math.Max(z, job.To));
                _done += job.To - job.From + 1;
                if (lines.Count >= Save) Store();
                Progress?.Invoke(_done, _total);
            }
        }
        finally
        {
            stop.Cancel();
            foreach (var r in asked) try { await r; } catch (Exception) { }
            Store(); // also after a stop or an error: everything up to here is complete
        }
    }
}
