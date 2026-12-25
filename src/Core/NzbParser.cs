using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace NzbLeecher.Core;

public static partial class NzbParser
{
    [GeneratedRegex("\"([^\"]+)\"")] private static partial Regex Quoted();
    [GeneratedRegex(@"([^\s\[\]()]+\.[A-Za-z0-9]{2,5})(?=\s|$)")] private static partial Regex BareName();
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
        var b = BareName().Match(subject);
        return b.Success ? b.Groups[1].Value : "";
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
