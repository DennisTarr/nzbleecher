using System.Buffers.Text;
using System.Globalization;
using System.IO.Hashing;
using System.Text;

namespace NzbLeecher.Core;

public readonly record struct YEncPart(string Name, long FileSize, long Offset, int Length);

public static class YEnc
{
    /// <summary>Decodes a dot-stuffed article body in place. The result starts at index 0 of the buffer.</summary>
    /// <exception cref="InvalidDataException">No yEnc data, wrong size or wrong CRC.</exception>
    public static YEncPart Decode(Span<byte> body)
    {
        int pos = 0;
        string? begin = null, part = null, end = null;
        while (pos < body.Length)
        {
            var line = Line(body, ref pos);
            if (line.StartsWith("=ybegin "u8)) { begin = (System.Text.Unicode.Utf8.IsValid(line) ? Encoding.UTF8 : Encoding.Latin1).GetString(line); break; }
        }
        if (begin is null) throw new InvalidDataException("no yEnc header");
        int save = pos;
        var second = Line(body, ref pos);
        if (second.StartsWith("=ypart "u8)) part = Encoding.Latin1.GetString(second); else pos = save;

        int w = 0;
        while (pos < body.Length)
        {
            var line = Line(body, ref pos);
            if (line.StartsWith("=yend"u8)) { end = Encoding.Latin1.GetString(line); break; }
            int i = line.Length > 1 && line[0] == '.' && line[1] == '.' ? 1 : 0;
            for (; i < line.Length; i++)
            {
                byte c = line[i];
                if (c == '=' && i + 1 < line.Length) c = (byte)(line[++i] - 64);
                body[w++] = (byte)(c - 42); // w never passes the read position: output is no longer than input
            }
        }
        if (end is null) throw new InvalidDataException("no yEnc trailer");

        long size = Number(begin, " size=") ?? throw new InvalidDataException("no size");
        int at = begin.IndexOf(" name=", StringComparison.Ordinal);
        string name = at < 0 ? "" : begin[(at + 6)..].Trim();
        long first = part is null ? 1 : Number(part, " begin=") ?? throw new InvalidDataException("no part begin");
        long last = part is null ? size : Number(part, " end=") ?? throw new InvalidDataException("no part end");
        if (first < 1 || last > size || last - first + 1 != w) throw new InvalidDataException("yEnc size mismatch");

        string? crc = Text(end, " pcrc32=") ?? (part is null ? Text(end, " crc32=") : null);
        if (crc is not null && uint.TryParse(crc, NumberStyles.HexNumber, null, out uint expected)
            && Crc32.HashToUInt32(body[..w]) != expected) throw new InvalidDataException("yEnc CRC mismatch");
        return new YEncPart(name, size, first - 1, w);
    }

    private static Span<byte> Line(Span<byte> body, ref int pos)
    {
        var rest = body[pos..];
        int n = rest.IndexOf((byte)'\n');
        if (n < 0) { pos = body.Length; return rest; }
        pos += n + 1;
        return n > 0 && rest[n - 1] == '\r' ? rest[..(n - 1)] : rest[..n];
    }

    private static string? Text(string line, string key)
    {
        int i = line.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return null;
        i += key.Length;
        int e = line.IndexOf(' ', i);
        return e < 0 ? line[i..] : line[i..e];
    }

    private static long? Number(string line, string key) => long.TryParse(Text(line, key), out long v) ? v : null;
}
