using System.IO.Hashing;
using System.Text;
using System.Text.RegularExpressions;

namespace NzbLeecher.Core;

/// <summary>File names in subjects.</summary>
public static partial class ReleaseName
{
    [GeneratedRegex("\"([^\"]+)\"", RegexOptions.RightToLeft)] private static partial Regex Quoted();
    [GeneratedRegex(@"\.(vol\d+[+-]\d+|part\d+|par2|rar|r\d\d|7z|zip|\d{3}|mkv|mp4|avi|m4v|ts|iso|mp3|flac|epub|pdf)$", RegexOptions.IgnoreCase)] private static partial Regex Ending();

    /// <summary>The name in quotes, the last one: the one before it can be a title. Null without quotes.</summary>
    public static string? FileOf(string subject) => Quoted().Match(subject) is { Success: true } q ? q.Groups[1].Value.Trim() : null;

    /// <summary>The name without its endings, the same for all volumes of an archive.</summary>
    public static string Stem(string file)
    {
        file = file.Trim();
        for (string shorter; (shorter = Ending().Replace(file, "")).Length < file.Length && shorter.Length > 0;) file = shorter;
        return file;
    }
}

/// <summary>A finished download, kept without its NZB so that a long history costs nothing at the start.</summary>
public sealed record HistoryItem(long Id, string Name, string Folder, long Size, int Files, int Pars, string Poster, string Group, DateTime Posted, DateTime Finished, ulong[] Ids, string File)
{
    private const int IdCount = 8;

    public static HistoryItem From(NzbJob job, DateTime finished) => new(job.Id, job.Name, job.Folder, job.Files.Sum(f => f.TotalBytes), job.Files.Count(f => !f.IsPar2), job.Files.Count(f => f.IsPar2),
        job.Files[0].Poster, job.Group, job.Files[0].Posted, finished, IdsOf(job), ReleaseName.Stem((job.Files.Where(f => !f.IsPar2).MaxBy(f => f.TotalBytes) ?? job.Files[0]).Name));

    /// <summary>
    /// Fingerprint: the smallest hashes of the first article of each file. NZBs of the same post from different sites share some of
    /// them even when one site lists fewer files.
    /// </summary>
    public static ulong[] IdsOf(NzbJob job) => job.Files.Select(f => XxHash64.HashToUInt64(Encoding.ASCII.GetBytes(f.Segments[0].MessageId))).Distinct().Order().Take(IdCount).ToArray();

    /// <summary>Only the letters and digits: sites and file systems treat the other characters differently.</summary>
    public static string KeyOf(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();
}

/// <summary>What was downloaded or is in the queue.</summary>
public sealed class KnownPosts
{
    private readonly Dictionary<ulong, HistoryItem> _ids = [];
    private readonly Dictionary<string, List<long>> _names = [];

    public KnownPosts(IEnumerable<HistoryItem> items)
    {
        foreach (var i in items)
        {
            foreach (ulong id in i.Ids) _ids.TryAdd(id, i);
            foreach (string key in new[] { HistoryItem.KeyOf(i.Name), HistoryItem.KeyOf(i.File) }.Distinct().Where(k => k.Length >= 4))
            {
                if (!_names.TryGetValue(key, out var sizes)) _names[key] = sizes = [];
                sizes.Add(i.Size);
            }
        }
    }

    /// <summary>Certain: the same articles.</summary>
    public HistoryItem? Find(NzbJob job) => HistoryItem.IdsOf(job).Select(id => _ids.GetValueOrDefault(id)).FirstOrDefault(i => i is not null);

    /// <summary>For search results. The file name decides; the title of a single file does not, all episodes of a batch can share it.</summary>
    public bool Has(SiteResult r) => ReleaseName.FileOf(r.Name) is { } file ? Has(ReleaseName.Stem(file), r.Size) || (r.Files > 1 && Has(r.Title, r.Size)) : Has(r.Title, r.Size);

    /// <summary>Likely: the same name and about the same size. For lists, where the articles are not known yet.</summary>
    public bool Has(string name, long size) => _names.Count > 0 && _names.TryGetValue(HistoryItem.KeyOf(name), out var sizes)
        && sizes.Exists(s => s == 0 || size == 0 || Math.Abs(s - size) <= Math.Max(s, size) * 0.2);
}
