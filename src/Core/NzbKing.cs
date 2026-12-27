using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NzbLeecher.Core;

/// <summary>
/// nzbking.com: long retention, no interface for programs, NZBs only with a free account. The site deletes accounts that were not
/// used for 30 days. The cookies of the client keep the session, this signs in again when the site no longer knows it.
/// </summary>
public sealed partial class NzbKing(HttpClient http, SearchEngine engine)
{
    public const int PageSize = 25, AccountDays = 30;
    /// <summary>The site answered to the account with this user name.</summary>
    public static event Action<string>? Used;

    private static readonly SemaphoreSlim Turn = new(1);
    private static (string User, string Password)? _rejected; // not sent again and again

    [GeneratedRegex("""name="csrfmiddlewaretoken" value="([^"]+)""")] private static partial Regex Token();
    [GeneratedRegex("""<div class=['"]search-result['"]>""")] private static partial Regex RowStart();
    [GeneratedRegex("""<div class=['"]search-subject['"]>(.*?)<br>""", RegexOptions.Singleline)] private static partial Regex Subject();
    [GeneratedRegex("""<div id="([0-9a-f]{24})">""")] private static partial Regex Id();
    [GeneratedRegex("""parts:\s*(?:<[^>]*>\s*)?(\d+)/(\d+)""")] private static partial Regex Parts();
    [GeneratedRegex("""size:\s*([\d.]+)\s*([KMGT]?)B""")] private static partial Regex Size();
    [GeneratedRegex("""href="[^"]*/poster/([^"]*)""")] private static partial Regex Poster();
    [GeneratedRegex("""<div class=['"]search-groups['"]>(.*?)</div>""", RegexOptions.Singleline)] private static partial Regex Groups();
    [GeneratedRegex("""\b(?:a\.b|alt)\.[\w.+-]+""")] private static partial Regex Group();
    [GeneratedRegex("""<div class=['"]search-age['"]>\s*(\d+)\s*([a-z]*)""")] private static partial Regex Age();
    [GeneratedRegex("<[^>]+>")] private static partial Regex Tag();
    [GeneratedRegex(@"\s+")] private static partial Regex Space();
    [GeneratedRegex(@"[^\p{L}\p{N}]+")] private static partial Regex NoWord();

    private bool HasAccount => engine.User.Length > 0 && engine.Key.Length > 0;
    private static bool SignedIn(string page) => page.Contains("/logout/");
    private string NzbAddress(string id) => $"{engine.Base}/nzb:{id}/";

    // ---- account ---------------------------------------------------------------------------------------------------

    private async Task SignInAsync(bool retry, CancellationToken ct)
    {
        if (!HasAccount) throw new InvalidOperationException("needs a free account (Engines > Edit)");
        if (!retry && _rejected == (engine.User, engine.Key)) throw new InvalidOperationException(Rejected);
        string form = await http.GetStringAsync(engine.Base + "/signin.html", ct);
        if (Token().Match(form) is not { Success: true } token) throw new InvalidDataException("the sign-in page has changed");
        using var ask = new HttpRequestMessage(HttpMethod.Post, engine.Base + "/signin/")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrfmiddlewaretoken"] = token.Groups[1].Value, ["currenturl"] = "", ["user"] = engine.User, ["current-password"] = engine.Key }),
        };
        ask.Headers.Referrer = new Uri(engine.Base + "/");
        using var answer = await http.SendAsync(ask, ct);
        answer.EnsureSuccessStatusCode();
        int status;
        try { using var doc = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(ct)); status = doc.RootElement.GetProperty("status").GetInt32(); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { throw new InvalidDataException("the sign-in answer has changed"); }
        if (status == 2) { _rejected = (engine.User, engine.Key); throw new InvalidOperationException(Rejected); }
        if (status is not (0 or 1)) throw new InvalidOperationException("the sign-in does not work at the moment, try again later");
        _rejected = null;
        Used?.Invoke(engine.User);
    }

    private const string Rejected = "user name or password is wrong, or the account has expired";

    /// <summary>A page as the site shows it to the account.</summary>
    private async Task<string> PageAsync(string address, CancellationToken ct)
    {
        if (!HasAccount) await SignInAsync(false, ct); // throws
        await Turn.WaitAsync(ct);
        try
        {
            string page = await http.GetStringAsync(address, ct);
            if (!SignedIn(page))
            {
                await SignInAsync(false, ct);
                page = await http.GetStringAsync(address, ct);
                if (!SignedIn(page)) throw new InvalidDataException("the site did not keep the sign-in");
            }
            Used?.Invoke(engine.User);
            return page;
        }
        finally { Turn.Release(); }
    }

    /// <summary>Signs in and opens the account page, so that the account counts as used. Also tries a rejected password again.</summary>
    public async Task KeepAliveAsync(CancellationToken ct)
    {
        await Turn.WaitAsync(ct);
        try { await SignInAsync(true, ct); } finally { Turn.Release(); }
        await PageAsync(engine.Base + "/account/", ct);
    }

    /// <summary>When the account must be used again. Early enough that a few weeks without the program do no harm.</summary>
    public static bool IsDue(DateTime? lastUsed, DateTime now) => lastUsed is not { } t || now - t >= TimeSpan.FromDays(7);

    // ---- search ----------------------------------------------------------------------------------------------------

    /// <summary>In quotes the site wants all words, without them it also shows posts that hardly fit. Words with a minus stay outside.</summary>
    public static string Quote(string words)
    {
        if (words.Contains('"')) return words;
        var all = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string wanted = string.Join(' ', all.Where(w => w[0] != '-')), not = string.Join(' ', all.Where(w => w[0] == '-' && w.Length > 1));
        return ((wanted.Length > 0 ? $"\"{wanted}\" " : "") + not).Trim();
    }

    public async Task<SiteResults> ListAsync(ListQuery q, int start, CancellationToken ct)
    {
        if (q.Words.Length == 0) throw new InvalidOperationException("can only search for words");
        string page = await PageAsync($"{engine.Base}/?q={Uri.EscapeDataString(Quote(q.Words))}" + (q.Group.Length > 0 ? "&gr=" + Uri.EscapeDataString(q.GroupName) : "")
            + (q.MaxDays > 0 ? $"&from={DateTime.UtcNow.AddDays(-q.MaxDays):yyyy-MM-dd}" : "") + (start > 0 ? $"&o={start}" : ""), ct);
        var r = Read(page, DateTime.UtcNow, start);
        // The site only knows the exact poster with name and address, so the results are filtered here.
        return q.Poster.Length == 0 ? r : r with { Items = [.. r.Items.Where(x => x.Poster.Contains(q.PosterKey, StringComparison.OrdinalIgnoreCase))] };
    }

    /// <summary>Reads a result page. Sizes and ages are rough, the number of files is not given.</summary>
    public SiteResults Read(string html, DateTime now, int start = 0)
    {
        var items = new List<SiteResult>();
        foreach (string row in RowStart().Split(html).Skip(1))
        {
            var (id, subject, parts, size, age) = (Id().Match(row), Subject().Match(row), Parts().Match(row), Size().Match(row), Age().Match(row));
            if (!id.Success || !subject.Success) continue; // the line with the column names
            double bytes = size.Success ? double.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture) * Math.Pow(1024, " KMGT".IndexOf(size.Groups[2].Value.Length > 0 ? size.Groups[2].Value[0] : ' ')) : 0;
            int n = age.Success ? int.Parse(age.Groups[1].Value) : 0;
            var date = age.Groups[2].Value switch { "m" or "min" => now.AddMinutes(-n), "h" => now.AddHours(-n), "y" => now.AddYears(-n), _ => now.AddDays(-n) };
            string groups = string.Join(", ", Group().Matches(Tag().Replace(Groups().Match(row).Groups[1].Value, " ")).Select(g => new ListQuery("", "", g.Value).GroupName));
            items.Add(new(id.Groups[1].Value, Space().Replace(WebUtility.HtmlDecode(Tag().Replace(subject.Groups[1].Value, "")), " ").Trim(), Uri.UnescapeDataString(WebUtility.HtmlDecode(Poster().Match(row).Groups[1].Value)),
                date, (long)bytes, 0, parts.Success ? long.Parse(parts.Groups[1].Value) >= long.Parse(parts.Groups[2].Value) : null, groups, engine.Name, [NzbAddress(id.Groups[1].Value)]) { Account = engine });
        }
        if (items.Count == 0 && html.Contains("id=\"nzblist\"")) throw new InvalidDataException("the result page has changed");
        // Not by the links of the page: a page with 24 results has no "next" although more follow. Only a clearly shorter page is the last one.
        return new(engine.Name, items, -1, items.Count >= PageSize / 2 ? start + PageSize : -1);
    }

    // ---- NZB -------------------------------------------------------------------------------------------------------

    public async Task<string> NzbAsync(string address, CancellationToken ct)
    {
        for (int i = 0; ; i++)
        {
            using var answer = await http.GetAsync(address, ct);
            if (answer.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
            {
                answer.EnsureSuccessStatusCode();
                string xml = await answer.Content.ReadAsStringAsync(ct);
                if (!xml.Contains("<segment", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("the site did not send an NZB");
                Used?.Invoke(engine.User);
                return xml;
            }
            if (i > 0) throw new InvalidOperationException("the site refused the NZB although the account is signed in");
            await Turn.WaitAsync(ct);
            try { await SignInAsync(false, ct); } finally { Turn.Release(); }
        }
    }

    /// <summary>One post by its header. The site searches loosely, so only an NZB that has the header in it counts.</summary>
    public async Task<FoundPost?> FindAsync(string header, CancellationToken ct)
    {
        string key = Plain(header);
        if (key.Length == 0) return null;
        var found = await ListAsync(new ListQuery(NoWord().Replace(header, " ").Trim()), 0, ct);
        foreach (var r in found.Items.OrderByDescending(r => Plain(r.Name).Contains(key, StringComparison.OrdinalIgnoreCase)).Take(3))
        {
            string xml = await NzbAsync(r.Nzbs[0], ct);
            if (Plain(WebUtility.HtmlDecode(xml)).Contains(key, StringComparison.OrdinalIgnoreCase)) return FoundPost.FromXml(xml, engine.Name);
        }
        return null;
    }

    private static string Plain(string s) => NoWord().Replace(s, "");
}
