using System.Text;

namespace NzbLeecher.Core;

/// <summary>What an article shows when it is opened for reading: a message, or a file that is encoded in it.</summary>
/// <param name="Message">The raw message, null for a file.</param>
/// <param name="Data">The decoded file. Null when it is too large, incomplete or damaged.</param>
public sealed record ArticleContent(byte[]? Message, string FileName = "", long Size = 0, byte[]? Data = null)
{
    /// <summary>Reads a message, or a file with all its articles up to the limit. Null when the server does not have it.</summary>
    public static async Task<ArticleContent?> ReadAsync(NntpConnection connection, IReadOnlyList<string> articles, long limit, CancellationToken ct)
    {
        if (articles.Count == 0 || await connection.ArticleAsync(articles[0], ct) is not { } raw) return null;
        if (raw.AsSpan().IndexOf("\n=ybegin "u8) < 0) return new(raw);
        byte[]? data = null;
        string name = "";
        long size = 0, have = 0;
        foreach (string id in articles)
        {
            if (await connection.BodyAsync(id, ct) is not { } body) return new(null, name, size);
            YEncPart part;
            try { part = YEnc.Decode(body.Span); }
            catch (InvalidDataException) { return new(null, name, size); }
            if (data is null)
            {
                (name, size) = (part.Name, part.FileSize);
                if (size > limit) return new(null, name, size);
                data = new byte[size];
            }
            if (part.FileSize != size) return new(null, name, size);
            body.Span[..part.Length].CopyTo(data.AsSpan((int)part.Offset));
            have += part.Length;
        }
        return new(null, name, size, have == size ? data : null);
    }

    /// <summary>The file as text, or null when it is something else.</summary>
    public string? AsText()
    {
        if (Data is null || Data.Any(b => b < 32 && b is not (9 or 10 or 12 or 13 or 27))) return null;
        return System.Text.Unicode.Utf8.IsValid(Data) ? Encoding.UTF8.GetString(Data) : Encoding.Latin1.GetString(Data);
    }
}
