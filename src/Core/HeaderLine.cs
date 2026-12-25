using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace NzbLeecher.Core;

/// <summary>One article header, with the keys that combine articles to files and files to posts.</summary>
public sealed partial class HeaderLine
{
    public string Subject = "", Poster = "", Id = "", SetName = "";
    public DateTime Date;
    public long Bytes, FileKey, SetKey;
    public int Part = 1, Parts = 1, Files;
    /// <summary>Obfuscated single article: a large article without counter, file name or yEnc mark. Useless without its NZB.</summary>
    public bool Junk;
    /// <summary>A message to read, not a piece of a file.</summary>
    public bool Text;

    [GeneratedRegex(@"\((\d+)/(\d+)\)", RegexOptions.RightToLeft)] private static partial Regex PartCounter();
    [GeneratedRegex(@"[\[(]\s*(\d+)\s*(?:/| of )\s*(\d+)\s*[\])]", RegexOptions.IgnoreCase)] private static partial Regex FileCounter();
    [GeneratedRegex("\"([^\"]+)\"")] private static partial Regex Quoted();
    [GeneratedRegex(@"[^\s""\[\]()<>]+\.[A-Za-z][A-Za-z0-9]{1,4}(?=\s|$)")] private static partial Regex BareFile();
    [GeneratedRegex(@"(\.part\d+)?\.rar$|\.[r-z]\d\d$|\.vol\d+[+-]\d+(\.par2)?$|\.par2$|\.\d{3}$|\.(nzb|nfo|sfv|srr|srs|md5|zip|7z|jpe?g|png|txt|mkv|mp4|avi|mp3|flac|iso)$", RegexOptions.IgnoreCase)] private static partial Regex Ending();
    [GeneratedRegex(@"\byenc\b", RegexOptions.IgnoreCase)] private static partial Regex YEncWord();
    [GeneratedRegex(@"^((re|aw|fwd?|wg)(\[\d+\])?:\s*)+", RegexOptions.IgnoreCase)] private static partial Regex Reply();
    [GeneratedRegex(@"(https?://|www\.)\S+", RegexOptions.IgnoreCase)] private static partial Regex Address();
    [GeneratedRegex(@"\.(rar|[r-z]\d\d|par2|7z|zip|\d{3})(?![\p{L}\p{N}])", RegexOptions.IgnoreCase)] private static partial Regex Volume();
    [GeneratedRegex(@"[\p{L}\p{N}]{5,}")] private static partial Regex Word();
    [GeneratedRegex(@"\s{2,}")] private static partial Regex Spaces();

    /// <summary>Reads the lines of an overview reply.</summary>
    public static List<HeaderLine> Parse(ReadOnlySpan<byte> data)
    {
        var list = new List<HeaderLine>(5000);
        while (data.Length > 0)
        {
            int end = data.IndexOf((byte)'\n');
            var line = end < 0 ? data : data[..end];
            data = end < 0 ? default : data[(end + 1)..];
            var f = Decode(line).TrimEnd('\r').Split('\t');
            if (f.Length < 7 || f[4].Length < 3) continue;
            list.Add(Create(Words(f[1]), Words(f[2]), HeaderPool.ParseDate(f[3]) ?? DateTime.UnixEpoch, f[4].Trim('<', '>', ' '), long.TryParse(f[6], out long b) ? b : 0));
        }
        return list;
    }

    private static string Decode(ReadOnlySpan<byte> line)
    {
        if (System.Text.Ascii.IsValid(line)) return Encoding.ASCII.GetString(line);
        return System.Text.Unicode.Utf8.IsValid(line) ? Encoding.UTF8.GetString(line) : Encoding.Latin1.GetString(line);
    }

    // "=?utf-8?B?...?=" words of text messages
    private static string Words(string s) => s.Contains("=?", StringComparison.Ordinal) ? MimeKit.Utils.Rfc2047.DecodeText(Encoding.UTF8.GetBytes(s)) : s;

    public static HeaderLine Create(string subject, string poster, DateTime date, string id, long bytes)
    {
        var h = new HeaderLine { Subject = subject, Poster = poster, Date = date, Id = id, Bytes = bytes };
        string rest = subject;
        var part = PartCounter().Match(subject);
        if (part.Success && int.TryParse(part.Groups[1].Value, out int n) && int.TryParse(part.Groups[2].Value, out int of) && of > 0 && n <= of)
        { h.Part = n; h.Parts = of; rest = subject.Remove(part.Index, part.Length); }
        var quoted = Quoted().Match(rest);
        bool yenc = YEncWord().IsMatch(rest);
        h.Text = !yenc && !(part.Success && h.Parts > 1) && !(quoted.Success && part.Success);
        if (h.Text && bytes > 60_000) { h.Junk = true; h.Text = false; }
        if (h.Text || h.Junk)
        {
            h.Part = h.Parts = 1;
            h.SetName = Reply().Replace(subject, "").Trim();
            if (h.SetName.Length == 0) h.SetName = "(no subject)";
            h.FileKey = Hash("m", id);
            h.SetKey = Hash("t", h.SetName.ToLowerInvariant());
            return h;
        }

        h.FileKey = Hash(rest, poster);
        var counter = FileCounter().Match(rest);
        if (counter.Success) { _ = int.TryParse(counter.Groups[2].Value, out h.Files); rest = rest.Remove(counter.Index, counter.Length); quoted = Quoted().Match(rest); }
        string file = quoted.Success ? quoted.Groups[1].Value : BareFile().Match(rest) is { Success: true } b ? b.Value : "";
        string stem = file.Trim();
        for (int i = 0; i < 3; i++)
        {
            string shorter = Ending().Replace(stem, "");
            if (shorter.Length == stem.Length || shorter.Length == 0) break;
            stem = shorter;
        }
        string words = quoted.Success ? rest.Remove(quoted.Index, quoted.Length) : file.Length > 0 ? rest.Replace(file, "") : rest;
        words = Spaces().Replace(YEncWord().Replace(words, " "), " ").Trim(' ', '-', '|', '.', ':', '_');
        // "Title 123 [02/99] - "title.123._Screen.jpg"": the text before the file name names the upload when it shares a word
        // with the file name. Then files with other names belong to it too. A general text ("thanks to all") shares none.
        string title = quoted.Success ? Spaces().Replace(rest[..quoted.Index], " ").Trim(' ', '-', '|', '.', ':', '_') : "";
        if (h.Files > 1 && SharesWord(title, stem))
        {
            h.SetName = title;
            h.SetKey = Hash("title " + title, poster + h.Files);
            return h;
        }
        h.SetName = stem.Length == 0 ? (words.Length > 0 ? words : subject) : words.Length > 2 ? $"{words} - {stem}" : stem;
        h.SetKey = Hash(stem.Length > 0 ? stem : words, poster + h.Files);
        return h;
    }

    /// <summary>A volume or repair file, of no use without the others.</summary>
    public static bool IsVolume(string subject) => Volume().IsMatch(subject);

    private static bool SharesWord(string title, string file)
    {
        title = Address().Replace(title, " "); // the site of the poster is often in all of his file names
        foreach (var w in Word().EnumerateMatches(title))
            if (file.AsSpan().Contains(title.AsSpan(w.Index, w.Length), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static long Hash(string a, string b)
    {
        var h = new XxHash3();
        h.Append(MemoryMarshal.AsBytes(a.AsSpan()));
        h.Append([0, 0]);
        h.Append(MemoryMarshal.AsBytes(b.AsSpan()));
        return (long)h.GetCurrentHashAsUInt64();
    }
}
