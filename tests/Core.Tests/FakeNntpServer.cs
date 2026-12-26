using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Core.Tests;

public enum Fault { None, Hang, HangMidBody, Drop, Missing, Corrupt }

/// <summary>Local news server that misbehaves on request.</summary>
public sealed class FakeNntpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    public ConcurrentDictionary<string, byte[]> Articles { get; } = new();
    /// <summary>Fault and how many times it happens for this article.</summary>
    public ConcurrentDictionary<string, (Fault Fault, int Times)> Faults { get; } = new();
    public ConcurrentDictionary<string, int> Served { get; } = new();
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int DelayMs;
    /// <summary>Groups with invented headers: first and last number, and the overview line of a number.</summary>
    public Dictionary<string, (long First, long Last, Func<long, string> Line)> Groups { get; } = [];
    public bool Compression;
    public long HeadersSent;
    public int FailOverviews;
    /// <summary>So many header requests never get an answer, and how many did hang.</summary>
    public int HangOverviews, Hung;
    /// <summary>How many logins are answered with "too many connections".</summary>
    public int RefuseLogins;

    public FakeNntpServer() { _listener.Start(); _ = AcceptAsync(); }

    private async Task AcceptAsync()
    {
        try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token)); }
        catch (Exception) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using var _ = client;
            var s = client.GetStream();
            using var reader = new StreamReader(s, Encoding.Latin1);
            await Send(s, "200 ready\r\n");
            bool zip = false;
            (long First, long Last, Func<long, string> Line) group = (1, 0, _ => "");
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                if (line.StartsWith("AUTHINFO USER")) { await Send(s, "381 more\r\n"); continue; }
                if (line == "QUIT") return;
                if (line.StartsWith("AUTHINFO PASS") && Interlocked.Decrement(ref RefuseLogins) >= 0) { await Send(s, "502 Too many connections\r\n"); return; }
                if (line.StartsWith("AUTHINFO PASS")) { await Send(s, line.EndsWith(" secret") ? "281 ok\r\n" : "481 no\r\n"); continue; }
                if (line.StartsWith("XFEATURE")) { zip = Compression; await Send(s, Compression ? "290 enabled\r\n" : "500 what\r\n"); continue; }
                if (line.StartsWith("LIST COUNTS")) { await Send(s, "500 what\r\n"); continue; }
                if (line.StartsWith("LIST ACTIVE")) { await Send(s, "215 list\r\n" + string.Concat(Groups.Select(g => $"{g.Key} {g.Value.Last} {g.Value.First} y\r\n")) + ".\r\n"); continue; }
                if (line.StartsWith("ARTICLE ") && Articles.TryGetValue(line[9..^1], out var whole))
                { await Send(s, "220 0 x\r\nFrom: a <a@b>\r\nSubject: file\r\n\r\n"); await s.WriteAsync(whole); continue; }
                if (line.StartsWith("ARTICLE ")) { await Send(s, "220 0 x\r\nFrom: =?utf-8?Q?J=C3=BCrgen?= <a@b>\r\nSubject: Hallo\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n..dot\r\nGr\u00c3\u00bc\u00c3\u009fe\r\n.\r\n"); continue; }
                if (line.StartsWith("GROUP "))
                {
                    if (Groups.TryGetValue(line[6..], out var g)) { group = g; await Send(s, $"211 {g.Last - g.First + 1} {g.First} {g.Last} {line[6..]}\r\n"); }
                    else await Send(s, "411 no such group\r\n");
                    continue;
                }
                if (line.StartsWith("XOVER "))
                {
                    if (DelayMs > 0) await Task.Delay(DelayMs, _stop.Token);
                    var range = line[6..].Split('-').Select(long.Parse).ToArray();
                    var text = new StringBuilder();
                    for (long i = Math.Max(range[0], group.First); i <= Math.Min(range[1], group.Last); i++) { text.Append(group.Line(i)).Append("\r\n"); Interlocked.Increment(ref HeadersSent); }
                    if (range[1] - range[0] > 100 && Interlocked.Decrement(ref FailOverviews) >= 0) return;
                    if (range[1] - range[0] > 100 && Interlocked.Decrement(ref HangOverviews) >= 0) { Interlocked.Increment(ref Hung); await Task.Delay(-1, _stop.Token); }
                    var plain = Encoding.Latin1.GetBytes(text.Append(".\r\n").ToString());
                    await Send(s, zip ? "224 follows [COMPRESS=GZIP]\r\n" : "224 follows\r\n");
                    if (zip)
                    {
                        var ms = new MemoryStream();
                        using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Fastest, true)) z.Write(plain);
                        plain = ms.ToArray();
                    }
                    await s.WriteAsync(plain, _stop.Token);
                    continue;
                }
                string id = line["BODY <".Length..^1];
                var fault = Fault.None;
                if (Faults.TryGetValue(id, out var f) && f.Times > 0) { fault = f.Fault; Faults[id] = (f.Fault, f.Times - 1); }
                if (DelayMs > 0) await Task.Delay(DelayMs, _stop.Token);
                if (fault == Fault.Drop) return;
                if (fault == Fault.Hang) { await Task.Delay(-1, _stop.Token); }
                if (fault == Fault.Missing || !Articles.TryGetValue(id, out var body)) { await Send(s, "430 no such article\r\n"); continue; }
                if (fault == Fault.Corrupt) { body = (byte[])body.Clone(); int at = body.Length / 2; while (body[at] is < 70 or > 200) at++; body[at]++; }
                await Send(s, "222 body\r\n");
                if (fault == Fault.HangMidBody) { await s.WriteAsync(body.AsMemory(0, body.Length / 2), _stop.Token); await Task.Delay(-1, _stop.Token); }
                await s.WriteAsync(body, _stop.Token);
                Served.AddOrUpdate(id, 1, (_, n) => n + 1);
            }
        }
        catch (Exception) { }
    }

    private static ValueTask Send(Stream s, string text) => s.WriteAsync(Encoding.Latin1.GetBytes(text));

    /// <summary>Splits data into yEnc articles and returns the NZB file element.</summary>
    public string Post(string name, byte[] data, int partSize = 5000)
    {
        int parts = (data.Length + partSize - 1) / partSize;
        var xml = new StringBuilder($"<file poster=\"demo &lt;demo@test&gt;\" date=\"1764500000\" subject=\"[1/1] - &quot;{name}&quot; yEnc (1/{parts})\"><groups><group>alt.binaries.test</group></groups><segments>");
        for (int p = 0; p < parts; p++)
        {
            string id = $"{Uri.EscapeDataString(name)}.{p + 1}@test"; // ids have no spaces
            int start = p * partSize, len = Math.Min(partSize, data.Length - start);
            Articles[id] = Encode(name, data, start, len, p + 1, parts);
            xml.Append($"<segment bytes=\"{len}\" number=\"{p + 1}\">{id}</segment>");
        }
        return xml.Append("</segments></file>").ToString();
    }

    public static byte[] Encode(string name, byte[] data, int start, int len, int part, int total)
    {
        var o = new MemoryStream();
        void Text(string t) => o.Write(Encoding.UTF8.GetBytes(t));
        Text($"=ybegin part={part} total={total} line=128 size={data.Length} name={name}\r\n=ypart begin={start + 1} end={start + len}\r\n");
        int col = 0;
        for (int i = start; i < start + len; i++)
        {
            byte c = (byte)(data[i] + 42);
            if (col == 0 && c == '.') o.WriteByte((byte)'.');
            if (c is 0 or 10 or 13 or (byte)'=') { o.WriteByte((byte)'='); c += 64; col++; }
            o.WriteByte(c);
            if (++col >= 128) { Text("\r\n"); col = 0; }
        }
        if (col > 0) Text("\r\n");
        Text($"=yend size={len} part={part} pcrc32={Crc32.HashToUInt32(data.AsSpan(start, len)):x8}\r\n.\r\n");
        return o.ToArray();
    }

    public void Dispose() { _stop.Cancel(); _listener.Stop(); }
}
