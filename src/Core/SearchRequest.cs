using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace NzbLeecher.Core;

/// <summary>What to look for: from an nzblnk link or entered by hand.</summary>
public sealed partial record SearchRequest
{
    public required string Header { get; init; }
    public string Title { get; init; } = "";
    public string Password { get; init; } = "";
    public IReadOnlyList<string> Groups { get; init; } = [];
    public DateTime? Date { get; init; }
    /// <summary>The link gave the exact time, not only the day.</summary>
    public bool ExactTime { get; init; }

    [GeneratedRegex(@"^nzblnk:(//)?/?\?", RegexOptions.IgnoreCase)] private static partial Regex Scheme();

    public static bool IsLink(string? text) => text is not null && Scheme().IsMatch(text.Trim());

    public static SearchRequest Parse(string link)
    {
        string text = link.Trim();
        var m = Scheme().Match(text);
        if (!m.Success) throw new FormatException("This is not an NZB link");
        var fields = text[m.Length..].Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .Select(p => (Key: p[0].ToLowerInvariant(), Value: WebUtility.UrlDecode(p[1]).Trim())).Where(p => p.Value.Length > 0).ToList();
        string One(string key) => fields.FirstOrDefault(f => f.Key == key).Value ?? "";
        return Create(One("h"), WebUtility.HtmlDecode(One("t")), One("p"), string.Join(',', fields.Where(f => f.Key == "g").Select(f => f.Value)), One("d"));
    }

    public static SearchRequest Create(string header, string title, string password, string groups, string date)
    {
        header = header.Trim();
        if (header.Length < 4) throw new FormatException("The header is missing or too short to search for");
        DateTime? day = null;
        bool exact = false;
        if (long.TryParse(date.Trim(), out long unix) && unix is > 100_000_000 and < 32503680000) { day = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime; exact = true; }
        else if (DateTime.TryParseExact(date.Trim(), ["d.M.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) day = d.ToUniversalTime();
        return new SearchRequest
        {
            Header = header, Title = title.Trim().Length > 0 ? title.Trim() : header, Password = password.Trim(), Date = day, ExactTime = exact,
            Groups = groups.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(g => g.StartsWith("a.b.", StringComparison.OrdinalIgnoreCase) ? "alt.binaries." + g[4..] : g)
                .Where(g => g.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+')).Distinct().ToList(),
        };
    }
}
