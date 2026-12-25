using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace NzbLeecher.Core;

/// <summary>A post collected from headers or read from an NZB, with what is missing according to its own counters.</summary>
public sealed partial class FoundPost(string source)
{
    private sealed class PostFile
    {
        public required string Subject;
        public string Poster = "";
        public DateTime Date;
        public int Number, Total, Expected = 1;
        public readonly SortedDictionary<int, (string Id, long Bytes)> Segments = [];
    }

    [GeneratedRegex(@"\((\d+)/(\d+)\)", RegexOptions.RightToLeft)] private static partial Regex Part();
    [GeneratedRegex(@"[\[(](\d+)(?:/| of )(\d+)[\])]", RegexOptions.IgnoreCase)] private static partial Regex FileNumber();

    private readonly Dictionary<string, PostFile> _files = [];
    private readonly HashSet<string> _groups = [];
    public string Source { get; } = source;
    public int Files => _files.Count;
    public int MissingFiles { get; private set; }
    public long Segments { get; private set; }
    public long TotalSegments { get; private set; }
    public long Bytes { get; private set; }
    public double MissingPercent => TotalSegments == 0 ? 0 : 100.0 * (TotalSegments - Segments) / TotalSegments;
    /// <summary>The subjects say how many files there are, and all of them are here in full.</summary>
    public bool Complete { get; private set; }

    public void Add(string subject, string poster, DateTime date, string id, long bytes, string group)
    {
        int segment = 1, total = 1;
        string key = subject;
        var part = Part().Match(subject);
        if (part.Success && int.TryParse(part.Groups[1].Value, out segment) && int.TryParse(part.Groups[2].Value, out total)) key = subject.Remove(part.Index, part.Length);
        if (segment == 0) return; // a preview text, not data
        if (!_files.TryGetValue(key, out var file))
        {
            _files[key] = file = new PostFile { Subject = subject, Poster = poster, Date = date };
            var number = FileNumber().Match(key);
            if (number.Success && int.TryParse(number.Groups[1].Value, out int n) && int.TryParse(number.Groups[2].Value, out int of)) (file.Number, file.Total) = (n, of);
        }
        if (segment == 1) file.Subject = subject;
        file.Expected = Math.Max(file.Expected, total);
        file.Segments.TryAdd(segment, (id, bytes));
        if (group.Length > 0) _groups.Add(group);
    }

    /// <summary>The subject with the counter of another article of the same file.</summary>
    internal static string WithPart(string subject, int number, int total)
    {
        var part = Part().Match(subject);
        return part.Success ? subject.Remove(part.Index, part.Length).Insert(part.Index, $"({number}/{part.Groups[2].Value})") : $"{subject} ({number}/{total})";
    }

    /// <summary>Updates the counters.</summary>
    public void Count()
    {
        Segments = _files.Values.Sum(f => (long)f.Segments.Count);
        TotalSegments = _files.Values.Sum(f => (long)Math.Max(f.Expected, f.Segments.Count));
        Bytes = _files.Values.Sum(f => f.Segments.Values.Sum(s => s.Bytes));
        int total = _files.Values.Select(f => f.Total).DefaultIfEmpty(0).Max();
        MissingFiles = Math.Max(0, total - _files.Values.Where(f => f.Number > 0).Select(f => f.Number).Distinct().Count());
        Complete = total > 0 && MissingFiles == 0 && Segments >= TotalSegments;
    }

    public string ToXml()
    {
        XNamespace ns = "http://www.newzbin.com/DTD/2003/nzb";
        static string Clean(string s) => new(s.Where(c => c >= ' ' && !char.IsSurrogate(c) && c < 0xFFFE).ToArray());
        return new XElement(ns + "nzb", _files.Values.OrderBy(f => f.Number).ThenBy(f => f.Subject, StringComparer.Ordinal).Select(f =>
            new XElement(ns + "file", new XAttribute("poster", Clean(f.Poster)),
                new XAttribute("date", f.Date == default ? 0 : new DateTimeOffset(DateTime.SpecifyKind(f.Date, DateTimeKind.Utc)).ToUnixTimeSeconds()), new XAttribute("subject", Clean(f.Subject)),
                new XElement(ns + "groups", _groups.Select(g => new XElement(ns + "group", g))),
                new XElement(ns + "segments", f.Segments.Select(s => new XElement(ns + "segment", new XAttribute("bytes", s.Value.Bytes), new XAttribute("number", s.Key), Clean(s.Value.Id)))))))
            .ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Reads an NZB from a search site to judge its completeness.</summary>
    public static FoundPost FromXml(string xml, string source)
    {
        var post = new FoundPost(source);
        foreach (var f in NzbParser.Parse(xml, "x").Files)
            foreach (var s in f.Segments)
            {
                // The subject of an NZB file carries the counter of one article: put the right number in.
                post.Add(WithPart(f.Subject, s.Number, f.Segments[^1].Number), f.Poster, f.Posted, s.MessageId, s.Bytes, f.Group);
            }
        post.Count();
        return post;
    }
}
