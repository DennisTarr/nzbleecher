using System.Buffers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace NzbLeecher.Core;

public sealed record ServerSettings
{
    public string Host { get; init; } = "";
    public int Port { get; init; } = 563;
    public bool UseTls { get; init; } = true;
    public string User { get; init; } = "";
    public string Password { get; init; } = "";
    public int Connections { get; init; } = 20;
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(20);
}

public class NntpException(int code, string message) : Exception(message) { public int Code { get; } = code; }

/// <summary>One connection. Every network wait is bounded by the idle timeout.</summary>
public sealed class NntpConnection(ServerSettings server, SpeedMeter meter) : IDisposable
{
    private readonly TcpClient _tcp = new() { NoDelay = true, ReceiveBufferSize = 1 << 20 };
    private Stream? _stream;
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
    private int _length;
    /// <summary>Bytes received of the current reply.</summary>
    public int Received => Volatile.Read(ref _length);

    public async Task ConnectAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(server.IdleTimeout);
        try
        {
            await _tcp.ConnectAsync(server.Host, server.Port, timeout.Token);
            _stream = _tcp.GetStream();
            if (server.UseTls)
            {
                var ssl = new SslStream(_stream);
                _stream = ssl;
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = server.Host }, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("connect timed out"); }

        Check(await ReplyAsync(ct), 200, 201);
        if (server.User.Length > 0)
        {
            int code = await CommandAsync("AUTHINFO USER " + Clean(server.User), ct);
            if (code == 381) code = await CommandAsync("AUTHINFO PASS " + Clean(server.Password), ct);
            if (code != 281) throw new NntpException(code, "login rejected: " + StatusText());
        }
    }

    /// <summary>Fetches a body. Null means the server does not have the article.</summary>
    public async Task<Memory<byte>?> BodyAsync(string messageId, CancellationToken ct)
    {
        int code = await CommandAsync($"BODY <{messageId}>", ct, multiLineCode: 222);
        if (code is 430 or 423 or 420) return null;
        Check(code, 222);
        int start = _buffer.AsSpan(0, _length).IndexOf((byte)'\n') + 1;
        return _buffer.AsMemory(start, _length - start - 3); // without the final ".\r\n"
    }

    /// <summary>Says goodbye before closing, so the server frees the session at once.</summary>
    public async Task CloseAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(1500);
            await _stream!.WriteAsync("QUIT\r\n"u8.ToArray(), limit.Token);
            await _stream.FlushAsync(limit.Token);
            _ = await _stream.ReadAtLeastAsync(new byte[3], 3, false, limit.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or NullReferenceException or InvalidOperationException) { }
        Dispose();
    }

    public string CurrentGroup { get; private set; } = "";
    /// <summary>First and last article number of the current group.</summary>
    public (long First, long Last) Bounds { get; private set; }

    /// <summary>Selects a group. False when the server does not carry it.</summary>
    public async Task<bool> GroupAsync(string group, CancellationToken ct)
    {
        if (CurrentGroup == group) return true;
        int code = await CommandAsync("GROUP " + Clean(group), ct);
        if (code == 411) return false;
        Check(code, 211);
        var p = StatusText().Split(' ');
        Bounds = (long.Parse(p[2]), long.Parse(p[3]));
        CurrentGroup = group;
        return true;
    }

    /// <summary>Asks for compressed overviews. Servers without it answer with an error and keep sending plain text.</summary>
    public async Task EnableCompressionAsync(CancellationToken ct) => await CommandAsync("XFEATURE COMPRESS GZIP TERMINATOR", ct);

    /// <summary>All groups of the server with their number of articles.</summary>
    public async Task<List<(string Name, long Articles)>> ListGroupsAsync(CancellationToken ct)
    {
        bool counts = true;
        int code = await CommandAsync("LIST COUNTS", ct, multiLineCode: 215);
        if (code != 215) { counts = false; code = await CommandAsync("LIST ACTIVE", ct, multiLineCode: 215); }
        Check(code, 215);
        var groups = new List<(string, long)>();
        foreach (string line in Encoding.UTF8.GetString(_buffer, 0, _length).Split('\n').Skip(1))
        {
            var p = line.TrimEnd('\r').Split(' ');
            if (p.Length < 4 || !long.TryParse(p[1], out long high) || !long.TryParse(p[2], out long low)) continue;
            groups.Add((p[0], counts && long.TryParse(p[3], out long n) ? n : Math.Max(0, high - low + 1)));
        }
        return groups;
    }

    /// <summary>A complete article as text message. Null when the server does not have it.</summary>
    public async Task<byte[]?> ArticleAsync(string messageId, CancellationToken ct)
    {
        int code = await CommandAsync($"ARTICLE <{Clean(messageId)}>", ct, multiLineCode: 220);
        if (code is 430 or 423 or 420) return null;
        Check(code, 220);
        int start = _buffer.AsSpan(0, _length).IndexOf((byte)'\n') + 1;
        string text = Encoding.Latin1.GetString(_buffer, start, _length - start - 3);
        return Encoding.Latin1.GetBytes(text.Replace("\n..", "\n."));
    }

    /// <summary>Header lines (number, subject, from, date, id, references, bytes, lines) of a range in the current group.</summary>
    public async Task<Memory<byte>> OverviewAsync(long first, long last, CancellationToken ct)
    {
        int code = await CommandAsync($"XOVER {first}-{last}", ct, multiLineCode: 224);
        if (code is 420 or 423) return Memory<byte>.Empty;
        Check(code, 224);
        int start = _buffer.AsSpan(0, _length).IndexOf((byte)'\n') + 1;
        return _buffer.AsMemory(start, Math.Max(0, _length - start - 3));
    }

    /// <summary>Replaces the compressed rest of the reply in the buffer by its plain text.</summary>
    private async Task InflateAsync(int start, CancellationToken ct)
    {
        var source = new ReplyStream(this, _buffer.AsSpan(start, _length - start).ToArray());
        await using var zlib = new System.IO.Compression.ZLibStream(source, System.IO.Compression.CompressionMode.Decompress);
        _length = start;
        while (true)
        {
            if (_length == _buffer.Length) Grow();
            int n = await zlib.ReadAsync(_buffer.AsMemory(_length), ct);
            if (n == 0) break;
            _length += n;
        }
        if (!_buffer.AsSpan(0, _length).EndsWith("\n.\r\n"u8)) throw new IOException("compressed reply is incomplete");
    }

    private async ValueTask<int> ReceiveAsync(Memory<byte> target, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(server.IdleTimeout);
        int n;
        try { n = await _stream!.ReadAsync(target, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("server stopped sending"); }
        if (n == 0) throw new IOException("server closed the connection");
        await meter.AddAsync(n, ct);
        return n;
    }

    /// <summary>What was already received, followed by the network.</summary>
    private sealed class ReplyStream(NntpConnection owner, byte[] head) : Stream
    {
        private int _at;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_at >= head.Length) return await owner.ReceiveAsync(buffer, ct);
            int n = Math.Min(buffer.Length, head.Length - _at);
            head.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private async Task<int> CommandAsync(string line, CancellationToken ct, int multiLineCode = -1)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(server.IdleTimeout);
        try
        {
            await _stream!.WriteAsync(Encoding.Latin1.GetBytes(line + "\r\n"), timeout.Token);
            await _stream.FlushAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("send timed out"); }
        return await ReplyAsync(ct, multiLineCode);
    }

    private async Task<int> ReplyAsync(CancellationToken ct, int multiLineCode = -1)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _length = 0;
        int code = -1;
        while (true)
        {
            if (_length == _buffer.Length) Grow();
            timeout.CancelAfter(server.IdleTimeout);
            int n;
            try { n = await _stream!.ReadAsync(_buffer.AsMemory(_length), timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("server stopped sending"); }
            if (n == 0) throw new IOException("server closed the connection");
            _length += n;
            timeout.CancelAfter(Timeout.InfiniteTimeSpan); // our own speed limit must not count as server silence
            await meter.AddAsync(n, ct);

            if (code < 0)
            {
                int eol = _buffer.AsSpan(0, _length).IndexOf((byte)'\n');
                if (eol < 0) continue;
                if (eol == 2 && _buffer[0] == '.')
                {   // late end mark of the previous compressed reply
                    _buffer.AsSpan(3, _length - 3).CopyTo(_buffer);
                    _length -= 3;
                    eol = _buffer.AsSpan(0, _length).IndexOf((byte)'\n');
                    if (eol < 0) continue;
                }
                if (eol < 3 || !int.TryParse(Encoding.ASCII.GetString(_buffer, 0, 3), out code)) throw new IOException("invalid reply");
                if (code == multiLineCode && _buffer.AsSpan(0, eol).IndexOf("COMPRESS=GZIP"u8) >= 0) { await InflateAsync(eol + 1, ct); return code; }
            }
            var data = _buffer.AsSpan(0, _length);
            if (code == multiLineCode ? data.EndsWith("\r\n.\r\n"u8) : data.EndsWith("\n"u8)) return code;
        }
    }

    private void Grow()
    {
        if (_buffer.Length >= 1 << 26) throw new IOException("article too large");
        var bigger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
        _buffer.AsSpan(0, _length).CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = bigger;
    }

    private static string Clean(string s) => s.Contains('\r') || s.Contains('\n') ? throw new ArgumentException("line break in login") : s;
    private string StatusText() => Encoding.Latin1.GetString(_buffer, 0, Math.Min(_length, 200)).Trim();
    private void Check(int code, params int[] ok) { if (!ok.Contains(code)) throw new NntpException(code, StatusText()); }

    public void Dispose()
    {
        _stream?.Dispose();
        _tcp.Dispose();
        var b = Interlocked.Exchange(ref _buffer, []);
        if (b.Length > 0) ArrayPool<byte>.Shared.Return(b);
    }
}

/// <summary>Counts received bytes and applies the overall speed limit.</summary>
/// <param name="parent">Counts and limits everything that this meter counts, too.</param>
public sealed class SpeedMeter(SpeedMeter? parent = null)
{
    private long _total;
    private readonly object _lock = new();
    private double _nextFree;
    /// <summary>Bytes per second, 0 = unlimited.</summary>
    public long Limit { get; set; }
    public long TotalBytes => Interlocked.Read(ref _total);

    public Task AddAsync(int bytes, CancellationToken ct)
    {
        Interlocked.Add(ref _total, bytes);
        if (parent is not null) return parent.AddAsync(bytes, ct);
        long limit = Limit;
        if (limit <= 0) return Task.CompletedTask;
        double wait;
        lock (_lock)
        {
            double now = Environment.TickCount64 / 1000.0;
            _nextFree = Math.Max(_nextFree, now) + (double)bytes / limit;
            wait = _nextFree - now;
        }
        return wait > 0.02 ? Task.Delay(TimeSpan.FromSeconds(Math.Min(wait, 30)), ct) : Task.CompletedTask;
    }
}
