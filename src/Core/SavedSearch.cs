using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NzbLeecher.Core;

/// <summary>A search that is repeated by itself. Saved in the settings file.</summary>
public sealed partial class SavedSearch
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Words { get; set; } = "";
    public string Poster { get; set; } = "";
    public string Group { get; set; } = "";
    public int MinMb { get; set; }
    /// <summary>0 = any size.</summary>
    public int MaxMb { get; set; }
    /// <summary>Download new posts, otherwise only list them.</summary>
    public bool Download { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>How far the first check goes back.</summary>
    public int FirstDays { get; set; } = 2;
    /// <summary>Older posts never count.</summary>
    public DateTime Start { get; set; }
    /// <summary>Last check that got an answer.</summary>
    public DateTime? LastCheck { get; set; }
    [JsonIgnore] public DateTime Tried { get; set; }
    [JsonIgnore] public string Status { get; set; } = "";
    [JsonIgnore] public string Title => Words.Length > 0 ? Words : Poster;

    // NZBIndex lists the repair and info files of an upload as posts of their own
    [GeneratedRegex(@"\.(par2|nfo|sfv|srr|srs|nzb)$", RegexOptions.IgnoreCase)] private static partial Regex Extra();
    [GeneratedRegex("-?\"[^\"]+\"|\\S+")] private static partial Regex Term();

    // " word word ": a word can then be found at its start and end
    private static string Tokens(string s) => " " + string.Join(' ', string.Concat(s.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ')).Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " ";

    /// <summary>
    /// The engines search with different rules, and a wrong download is worse than a missed one, so every result is checked here too.
    /// A word matches the beginning of a word (s01 finds S01E05), a word to leave out must match completely (-dub keeps Dublin).
    /// </summary>
    public bool Matches(SiteResult r)
    {
        if (r.Complete == false || (r.Size > 0 && (r.Size < MinMb * 1048576L || (MaxMb > 0 && r.Size > MaxMb * 1048576L)))) return false;
        if (Poster.Length > 0 && !r.Poster.Contains(new ListQuery("", Poster).PosterKey, StringComparison.OrdinalIgnoreCase)) return false;
        return !Extra().IsMatch(ReleaseName.FileOf(r.Name) ?? r.Name.Trim()) && HasWords(Tokens(r.Name), false);
    }

    private bool HasWords(string name, bool onlyWanted)
    {
        foreach (Match m in Term().Matches(Words))
        {
            bool without = m.Value[0] == '-';
            if (without && onlyWanted) continue;
            string words = Tokens(m.Value);
            if (words.Trim().Length == 0) continue;
            if (name.Contains(without ? words : words.TrimEnd()) == without) return false;
        }
        return true;
    }

    /// <summary>
    /// Several posters upload the same file under different titles, and all episodes of a batch can have the same title, so the file name
    /// counts, but only when it has all search words: "01.rar" says nothing.
    /// </summary>
    public string NameOf(SiteResult r) => ReleaseName.Stem(ReleaseName.FileOf(r.Name) ?? r.Name) is var file && HasWords(Tokens(file), true) ? file : r.Title;

    /// <summary>Identifies a release across engines, posters and checks. A hash, so ignored posts can be remembered without their names.</summary>
    public string KeyOf(SiteResult r)
    {
        string key = HistoryItem.KeyOf(NameOf(r));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.Length > 3 ? key : r.Engine + r.Id)), 0, 16);
    }

    /// <summary>
    /// Asks the engines for posts since the last check. Three days overlap, because sites list some posts late; posts that are still being
    /// uploaded are not complete and are found by a later check. Known are the keys of earlier matches.
    /// </summary>
    public async Task<(List<SiteResult> Found, List<string> Errors)> CheckAsync(SiteSearch sites, IReadOnlyCollection<SearchEngine> engines, IReadOnlySet<string> known, DateTime now, CancellationToken ct)
    {
        var from = LastCheck is { } last && last.AddDays(-3) > Start ? last.AddDays(-3) : Start;
        var query = new ListQuery(Words, Poster, Group, (int)Math.Ceiling((now - from).TotalDays) + 1);
        var all = new List<SiteResult>();
        var errors = new List<string>();
        Dictionary<string, int>? next = null;
        bool answered = false;
        for (int round = 0; round < 5; round++)
        {
            var answers = await sites.ListAsync(engines, query, next, ct);
            next = [];
            foreach (var a in answers)
            {
                if (a.Error.Length > 0) { errors.Add($"{a.Asked}: {a.Error}"); continue; }
                answered = true;
                all.AddRange(a.Items);
                if (a.Next >= 0 && a.Items.Count > 0 && a.Items.Min(i => i.Date) >= from) next[a.Asked] = a.Next; // newest first, so older pages are of no use
            }
            if (next.Count == 0) break;
        }
        if (answered) LastCheck = now;
        // Repair files can be a post of their own with the same name: the largest is the real one.
        var found = all.Where(r => r.Date >= from && Matches(r)).GroupBy(KeyOf).Where(g => !known.Contains(g.Key)).Select(g => g.MaxBy(r => r.Size)!).OrderBy(r => r.Date).ToList();
        return (found, errors);
    }
}
