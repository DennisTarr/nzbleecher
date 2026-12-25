using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace NzbLeecher.Core;

/// <summary>Connections of one server for reading headers. Broken ones are replaced, refused ones are tried again.</summary>
public sealed class HeaderPool : IAsyncDisposable
{
    private readonly ServerSettings server;
    private readonly SpeedMeter meter;
    private readonly Action<string>? log;
    private readonly Channel<NntpConnection> _pool = Channel.CreateUnbounded<NntpConnection>();
    private readonly CancellationTokenSource _ended;
    private readonly List<Task> _openers;
    private int _open, _slots;

    public HeaderPool(ServerSettings server, SpeedMeter meter, Action<string>? log, CancellationToken ct)
    {
        (this.server, this.meter, this.log) = (server, meter, log);
        _ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _slots = server.Connections;
        _openers = Enumerable.Range(0, server.Connections).Select(_ => OpenAsync(_ended.Token)).ToList();
    }

    public int OpenConnections => Volatile.Read(ref _open);

    public async ValueTask DisposeAsync()
    {
        _ended.Cancel();
        await Task.WhenAll(_openers);
        var closing = new List<Task>();
        while (_pool.Reader.TryRead(out var c)) closing.Add(c.CloseAsync());
        await Task.WhenAll(closing);
    }

    public static DateTime? ParseDate(string s)
    {
        int cut = s.IndexOf('(');
        if (cut > 0) s = s[..cut];
        s = s.Trim().Replace(" GMT", " +0000").Replace(" UTC", " +0000");
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : null;
    }

    /// <summary>Narrows down where in the group a date is, with several probes at a time.</summary>
    public async Task<(long Low, long High)> BoundAsync(string group, long low, long high, DateTime target, CancellationToken ct)
    {
        const int probes = 8;
        while (high - low > 20_000)
        {
            long step = (high - low) / (probes + 1);
            var at = Enumerable.Range(1, probes).Select(i => low + i * step).ToArray();
            var dates = await Task.WhenAll(at.Select(number => DateAtAsync(group, number, ct)));
            long newLow = low, newHigh = high;
            for (int i = 0; i < probes; i++)
            {
                if (dates[i] is not { } d) continue;
                if (d < target) newLow = at[i]; else { newHigh = at[i]; break; }
            }
            if (newLow == low && newHigh == high) break; // no usable answers
            (low, high) = (newLow, newHigh);
        }
        return (low, high);
    }

    private Task<DateTime?> DateAtAsync(string group, long number, CancellationToken ct) => UseAsync(async c =>
    {
        if (!await c.GroupAsync(group, ct)) return null;
        var data = await c.OverviewAsync(number, number + 20, ct);
        var dates = Encoding.Latin1.GetString(data.Span).Split('\n').Select(l => l.Split('\t')).Where(f => f.Length > 3).Select(f => ParseDate(f[3])).OfType<DateTime>().Order().ToList();
        return dates.Count > 0 ? dates[dates.Count / 2] : (DateTime?)null;
    }, ct);

    /// <summary>Runs one request on a free connection, with several attempts. A broken connection is replaced.</summary>
    /// <exception cref="IOException">All attempts failed.</exception>
    public async Task<T> UseAsync<T>(Func<NntpConnection, Task<T>> action, CancellationToken ct, int attempts = 3)
    {
        for (int attempt = 1; ; attempt++)
        {
            NntpConnection c;
            try { c = await _pool.Reader.ReadAsync(ct); }
            catch (ChannelClosedException e) { throw new IOException(e.InnerException?.Message ?? "no connection", e); }
            long started = Environment.TickCount64;
            try
            {
                var result = await action(c);
                _pool.Writer.TryWrite(c);
                return result;
            }
            catch (Exception e)
            {
                log?.Invoke($"{e.GetType().Name} after {Environment.TickCount64 - started} ms, received {c.Received}: {e.Message}");
                c.Dispose();
                Interlocked.Decrement(ref _open);
                _ = OpenAsync(_ended.Token);
                if (ct.IsCancellationRequested || e is not (IOException or TimeoutException or NntpException or SocketException or InvalidDataException)) throw;
                if (attempt >= attempts) throw new IOException(e.Message, e);
            }
        }
    }

    /// <summary>
    /// Fills one slot of the pool. A server that refuses (often because old sessions still count) is asked again for a
    /// minute while the other connections work. When the last slot gives up, the search ends with the error.
    /// </summary>
    private async Task OpenAsync(CancellationToken ct)
    {
        for (int attempt = 1; !ct.IsCancellationRequested; attempt++)
        {
            var c = new NntpConnection(server, meter);
            try
            {
                await c.ConnectAsync(ct);
                await c.EnableCompressionAsync(ct);
                Interlocked.Increment(ref _open);
                _pool.Writer.TryWrite(c);
                return;
            }
            catch (Exception e)
            {
                c.Dispose();
                if (ct.IsCancellationRequested) return;
                log?.Invoke($"connection refused, attempt {attempt}: {e.Message}");
                if (attempt >= 8 || e is NntpException { Code: 481 or 482 })
                {
                    if (Interlocked.Decrement(ref _slots) == 0) _pool.Writer.TryComplete(e);
                    return;
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, attempt * 2)), ct); } catch (OperationCanceledException) { return; }
        }
    }
}
