using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace NzbLeecher.Core;

public static partial class NzbParser
{
    [GeneratedRegex("\"([^\"]+)\"")] private static partial Regex Quoted();
    [GeneratedRegex(@"([^\s\[\]()""<>]+\.[A-Za-z0-9]{2,5})(?=\s|$)")] private static partial Regex BareName();
    [GeneratedRegex(@"\.(rar|[r-z]\d\d|\d{3}|par2|nzb|nfo|sfv|srr|srs|md5|zip|7z|tar|gz|exe|iso|bin|cue|img|jpe?g|png|gif|bmp|webp|txt|pdf|epub|mobi|cbr|cbz|srt|sub|idx|mkv|mp4|m4v|avi|wmv|mov|mpe?g|ts|vob|flv|webm|mp3|flac|m4a|m4b|ogg|wav)$", RegexOptions.IgnoreCase)] private static partial Regex KnownEnding();
    [GeneratedRegex(@"\{\{(.+?)\}\}")] private static partial Regex NamePassword();
    [GeneratedRegex(@"\.vol\d+[+-]\d+\.par2$", RegexOptions.IgnoreCase)] private static partial Regex Volume();

    public static NzbJob ParseFile(string path) => Parse(File.ReadAllText(path), Path.GetFileNameWithoutExtension(path));

    public static NzbJob Parse(string xml, string name)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var root = XDocument.Load(reader).Root ?? throw new InvalidDataException("Empty NZB");

        var passwordMeta = root.Descendants().Where(e => e.Name.LocalName == "meta"
            && string.Equals((string?)e.Attribute("type"), "password", StringComparison.OrdinalIgnoreCase)).ToList();
        string? password = passwordMeta.Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0);
        passwordMeta.ForEach(e => e.Remove()); // the stored copy must not hold the password in clear text

        var inName = NamePassword().Match(name);
        if (inName.Success)
        {
            password ??= inName.Groups[1].Value;
            name = name.Remove(inName.Index, inName.Length).Trim();
        }

        var files = new List<NzbFile>();
        foreach (var f in root.Elements().Where(e => e.Name.LocalName == "file"))
        {
            var segments = f.Descendants().Where(e => e.Name.LocalName == "segment")
                .Select(s => new Segment((int?)s.Attribute("number") ?? 0, (long?)s.Attribute("bytes") ?? 0, s.Value.Trim()))
                .Where(s => IsValidId(s.MessageId))
                .DistinctBy(s => s.Number).OrderBy(s => s.Number).ToArray();
            if (segments.Length == 0) continue;
            string subject = (string?)f.Attribute("subject") ?? "";
            string fileName = SafeName(NameFromSubject(subject), $"file{files.Count:D4}.bin");
            files.Add(new NzbFile
            {
                Index = files.Count, Subject = subject, Name = fileName, Segments = segments,
                Deferred = Volume().IsMatch(fileName),
                Poster = (string?)f.Attribute("poster") ?? "",
                Group = f.Descendants().FirstOrDefault(x => x.Name.LocalName == "group")?.Value.Trim() ?? "",
                Posted = long.TryParse((string?)f.Attribute("date"), out long date) && date is > 0 and < 32503680000 ? DateTimeOffset.FromUnixTimeSeconds(date).UtcDateTime : default,
            });
        }
        if (files.Count == 0) throw new InvalidDataException("The NZB contains no usable files");
        // Without a small index file a recovery volume has to serve as the index.
        if (files.Any(f => f.Deferred) && !files.Any(f => f.IsPar2 && !f.Deferred))
            files.Where(f => f.Deferred).MinBy(f => f.TotalBytes)!.Deferred = false;

        return new NzbJob
        {
            Name = SafeName(name, "download"), Password = password, Files = files,
            SourceXml = root.ToString(SaveOptions.DisableFormatting),
        };
    }

    // Guards the NNTP command line: a line break in an id would inject a second command.
    private static bool IsValidId(string id) => id.Length is > 0 and < 500 && id.All(c => c > ' ' && c < 127 && c != '<' && c != '>');

    private static string NameFromSubject(string subject)
    {
        var q = Quoted().Match(subject);
        if (q.Success) return q.Groups[1].Value;
        return BareNameIn(subject);
    }

    /// <summary>File name in a subject without quotes. The name of a site like "example.tv" can stand before it, so known file endings win.</summary>
    internal static string BareNameIn(string subject)
    {
        var names = BareName().Matches(subject).Select(m => m.Value).ToList();
        return names.FindLast(n => KnownEnding().IsMatch(n)) ?? names.FirstOrDefault() ?? "";
    }

    /// <summary>
    /// The name that the poster's program wrote into the article, when the subject does not state one clearly. Names in quotes are
    /// right as they are; without quotes only a part of the name or something else can be recognised. Null: keep the present name.
    /// </summary>
    internal static string? NameFromArticle(string subject, string articleName)
    {
        var q = Quoted().Match(subject);
        if (q.Success && Path.HasExtension(q.Groups[1].Value)) return null;
        string name = SafeName(articleName, "");
        return name.Length > 0 && (Path.HasExtension(name) || NameFromSubject(subject).Length == 0) ? name : null;
    }

    /// <summary>Turns any text into a plain file name: no folders, no reserved names.</summary>
    public static string SafeName(string name, string fallback)
    {
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.', ' ');
        if (name.Length > 180) name = name[..120] + name[^60..];
        if (name.Length == 0) return fallback;
        string stem = name.Split('.')[0].ToUpperInvariant();
        bool reserved = stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]));
        return reserved ? "_" + name : name;
    }
}
