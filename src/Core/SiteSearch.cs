using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace NzbLeecher.Core;

/// <summary>A post in the result list. Complete is null when the engine does not say. Nzbs are the addresses to try; they can contain a key, never log them.</summary>
public sealed record SiteResult(string Id, string Name, string Poster, DateTime Date, long Size, int Files, bool? Complete, string Group, string Engine, IReadOnlyList<string> Nzbs)
{
    /// <summary>The engine with its account when the NZB needs one.</summary>
    public SearchEngine? Account { get; init; }
    /// <summary>Name of the download: the file name without its ending when the subject has one.</summary>
    public string Title => HeaderLine.Create(Name, "", Date, "", 0).SetName;
}

/// <summary>Answer of one engine. Total is -1 when unknown, Next is where to continue or -1 at the end, Error is set when it did not answer.</summary>
public sealed record SiteResults(string Engine, IReadOnlyList<SiteResult> Items, int Total, int Next, string Error = "")
{
    /// <summary>The engine that was asked. Differs from Engine when another one stepped in.</summary>
    public string Asked { get; init; } = Engine;
    public IReadOnlyList<string> Messages { get; init; } = [];
}

public sealed record ListQuery(string Words, string Poster = "", string Group = "", int MaxDays = 0)
{
    public bool IsEmpty => Words.Length + Poster.Length + Group.Length == 0;
    /// <summary>The address in "Name &lt;a@b&gt;", which is what the sites index best.</summary>
    public string PosterKey => Poster.LastIndexOf('<') is >= 0 and var a && Poster.IndexOf('>', a) is > 0 and var z && z > a + 1 ? Poster[(a + 1)..z].Trim() : Poster.Trim();
    public string GroupName => Group.StartsWith("a.b.", StringComparison.OrdinalIgnoreCase) ? "alt.binaries." + Group[4..] : Group;
}

/// <summary>Asks search engines.</summary>
public sealed partial class SiteSearch(HttpClient http)
{
    private const int PageSize = 100;
    [GeneratedRegex(@"((\.| |_)-(\.| |_)|\.|_)+")] private static partial Regex Separators();
    [GeneratedRegex(@"<tr><td class=""break-keep"">.*?</tr>", RegexOptions.Singleline)] private static partial Regex BinRow();
    [GeneratedRegex(@"href=""/details/([^""]+)""[^>]*>(.*?)</a>", RegexOptions.Singleline)] private static partial Regex BinName();
    [GeneratedRegex(@">([\d.]+)\s?([KMGT]?B)</span>")] private static partial Regex BinSize();
    [GeneratedRegex(@">(\d+)(?:<!-- -->|\s)*(complete)?(?:<!-- -->|\s)*Files?<")] private static partial Regex BinFiles();
    [GeneratedRegex(@"href=""/search\?group=([^""]+)""")] private static partial Regex BinGroup();
    [GeneratedRegex(@"<td class=""min-w-20"">(\d+)\D*?(minute|hour|day|month|year)")] private static partial Regex BinAge();

    [GeneratedRegex(@"href=""/search\?poster=([^""]*)""")] private static partial Regex BinPoster();
    private static string E(string s) => Uri.EscapeDataString(s);

    // ---- one post by its header, for NZB links ---------------------------------------------------------------------

    /// <summary>Null when the engine has no result.</summary>
    public async Task<FoundPost?> SearchAsync(SearchEngine engine, string header, CancellationToken ct)
    {
        if (engine.Kind == EngineKind.NzbKing) return await new NzbKing(http, engine).FindAsync(header, ct);
        if (engine.Kind == EngineKind.WebPage)
        {
            string page = await http.GetStringAsync(engine.Address.Replace("{q}", E(header)).Replace("{words}", E(Separators().Replace(header, " "))), ct);
            var m = Regex.Match(page, engine.LinkPattern, RegexOptions.None, TimeSpan.FromSeconds(5));
            return m.Success ? FoundPost.FromXml(await http.GetStringAsync(engine.NzbAddress.Replace("{id}", WebUtility.HtmlDecode(m.Groups[1].Value)), ct), engine.Name) : null;
        }
        var r = await AskAsync(engine, new ListQuery(header), 0, ct);
        return r.Items.Count == 0 ? null : FoundPost.FromXml(await http.GetStringAsync(r.Items[0].Nzbs[0], ct), engine.Name);
    }

    // ---- result list -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Asks all engines at the same time, newest results first, 100 a page. Binsearch shows the same database as NZBIndex (its ids
    /// are the NZBIndex ids in Base64), so with both only NZBIndex is asked and Binsearch steps in when it fails.
    /// </summary>
    public async Task<IReadOnlyList<SiteResults>> ListAsync(IEnumerable<SearchEngine> engines, ListQuery query, IReadOnlyDictionary<string, int>? next, CancellationToken ct)
    {
        var list = engines.Where(e => e.Kind != EngineKind.WebPage).ToList(); // next: only these engines, from these positions
        var spare = list.Exists(e => e.Kind == EngineKind.NzbIndex) ? list.Find(e => e.Kind == EngineKind.Binsearch) : null;
        return await Task.WhenAll(list.Where(e => e != spare && (next is null || next.ContainsKey(e.Name))).Select(async e =>
        {
            int start = next?.GetValueOrDefault(e.Name) ?? 0;
            var r = await TryAsync(e, start);
            if (r.Error.Length == 0 || e.Kind != EngineKind.NzbIndex || spare is null) return r;
            var second = await TryAsync(spare, start);
            return second.Error.Length == 0 ? second with { Asked = e.Name } : r;
        }));

        async Task<SiteResults> TryAsync(SearchEngine e, int start)
        {
            try { return await AskAsync(e, query, start, ct); }
            catch (Exception x) when (!ct.IsCancellationRequested) { return new(e.Name, [], 0, -1, x is TaskCanceledException ? "no answer in time" : x is JsonException or XmlException ? "the answer is not readable" : x.Message); }
        }
    }

    private async Task<SiteResults> AskAsync(SearchEngine e, ListQuery q, int start, CancellationToken ct)
    {
        switch (e.Kind)
        {
            case EngineKind.NzbIndex:
                return ReadNzbIndex(await http.GetStringAsync($"{e.Base}/api/search?q={E(q.Words)}&max={PageSize}&page={start}" + (q.Poster.Length > 0 ? "&poster=" + E(q.PosterKey) : "")
                    + (q.Group.Length > 0 ? "&groups=" + E(q.GroupName) : "") + (q.MaxDays > 0 ? $"&maxage={q.MaxDays}" : ""), ct), e);
            case EngineKind.Binsearch:
                var r = ReadBinsearch(await http.GetStringAsync($"{e.Base}/search?q={E(q.Words)}&max={PageSize}&page={start + 1}" + (q.Poster.Length > 0 ? "&poster=" + E(q.PosterKey) : "")
                    + (q.Group.Length > 0 ? "&group=" + E(q.GroupName) : ""), ct), e, DateTime.UtcNow, start);
                if (q.MaxDays <= 0) return r;
                var recent = r.Items.Where(x => x.Date > DateTime.UtcNow.AddDays(-q.MaxDays)).ToList();
                return r with { Items = recent, Next = recent.Count == r.Items.Count ? r.Next : -1 };
            case EngineKind.NzbKing:
                return await new NzbKing(http, e).ListAsync(q, start, ct);
            case EngineKind.Newznab:
                // The interface knows no search by poster, so it only filters the results for words.
                if (q.Words.Length == 0) throw new InvalidOperationException("can only search for words");
                var n = ReadNewznab(await http.GetStringAsync($"{e.Api}?t=search&extended=1&limit={PageSize}&offset={start}&q={E(q.Words)}&apikey={E(e.Key)}" + (q.Group.Length > 0 ? "&group=" + E(q.GroupName) : "")
                    + (q.MaxDays > 0 ? $"&maxage={q.MaxDays}" : ""), ct), e, start);
                return n with
                {
                    Items = [.. n.Items.Where(x => (q.Poster.Length == 0 || x.Poster.Contains(q.PosterKey, StringComparison.OrdinalIgnoreCase)) && (q.Group.Length == 0 || x.Group.Length == 0 || x.Group.Contains(q.GroupName, StringComparison.OrdinalIgnoreCase)))],
                    Total = q.Poster.Length > 0 ? -1 : n.Total,
                };
            default: throw new InvalidOperationException("only for NZB links");
        }
    }

    /// <summary>Checks address and key. Returns a text for the user, throws when something is wrong.</summary>
    public async Task<string> TestAsync(SearchEngine e, CancellationToken ct)
    {
        if (e.Problem() is { } problem) throw new InvalidOperationException(problem);
        if (e.Kind == EngineKind.WebPage) { await http.GetStringAsync(e.Address.Replace("{q}", "test").Replace("{words}", "test"), ct); return "The page answers"; }
        if (e.Kind == EngineKind.NzbKing) await new NzbKing(http, e).KeepAliveAsync(ct);
        var r = await AskAsync(e, new ListQuery("linux"), 0, ct);
        return r.Items.Count > 0 ? "OK" : "Answers, but found nothing for \"linux\"";
    }

    /// <summary>The NZB of a result, from the first address that delivers one.</summary>
    public async Task<string> NzbAsync(SiteResult result, CancellationToken ct)
    {
        if (result.Account is { Kind: EngineKind.NzbKing } account) return await new NzbKing(http, account).NzbAsync(result.Nzbs[0], ct);
        Exception? last = null;
        foreach (string address in result.Nzbs)
            try
            {
                string xml = await http.GetStringAsync(address, ct);
                if (xml.Contains("<segment", StringComparison.OrdinalIgnoreCase)) return xml;
                last = new InvalidDataException(NewznabError(xml) ?? "the site did not send an NZB");
            }
            catch (Exception e) when (!ct.IsCancellationRequested) { last = e; }
        throw last ?? new InvalidDataException("the engine gave no address for the NZB");
    }

    // ---- reading the answers ---------------------------------------------------------------------------------------

    // Both sites deliver each other's posts, so one can replace the other.
    private static string IndexNzb(string site, string id) => $"{site}/api/download/{E(id)}.nzb";
    private static string BinNzb(string site, string id) => $"{site}/nzb?{E(Convert.ToBase64String(Encoding.ASCII.GetBytes(id)))}=on";
    private static string Site(EngineKind kind) => SearchEngine.Defaults.First(d => d.Kind == kind).Address;

    public static SiteResults ReadNzbIndex(string json, SearchEngine engine)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("content", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("unknown answer");
        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ToString() : "";
        static long Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n : 0;
        var items = list.EnumerateArray().Select(e => (Id: Text(e, "id"), E: e)).Where(x => x.Id.Length > 0).Select(x => new SiteResult(x.Id, Text(x.E, "name"), Text(x.E, "poster"),
            DateTimeOffset.FromUnixTimeSeconds(Number(x.E, "posted")).UtcDateTime, Number(x.E, "size"), (int)Number(x.E, "fileCount"), x.E.TryGetProperty("complete", out var c) && c.ValueKind == JsonValueKind.True,
            x.E.TryGetProperty("groups", out var g) && g.ValueKind == JsonValueKind.Array ? string.Join(", ", g.EnumerateArray().Select(n => n.ToString())) : "",
            engine.Name, [IndexNzb(engine.Base, x.Id), BinNzb(Site(EngineKind.Binsearch), x.Id)])).ToList();
        int total = items.Count, pages = 1, at = 0;
        if (data.TryGetProperty("page", out var p) && p.ValueKind == JsonValueKind.Object) { total = (int)Number(p, "totalElements"); pages = (int)Number(p, "totalPages"); at = (int)Number(p, "number"); }
        return new(engine.Name, items, total, at + 1 < pages ? at + 1 : -1);
    }

    /// <summary>Binsearch has no interface for programs, this reads its page. The ages are rough.</summary>
    public static SiteResults ReadBinsearch(string html, SearchEngine engine, DateTime now, int page = 0)
    {
        var items = new List<SiteResult>();
        foreach (Match row in BinRow().Matches(html))
        {
            var name = BinName().Match(row.Value);
            string id;
            try { id = Encoding.ASCII.GetString(Convert.FromBase64String(name.Groups[1].Value)); } catch (FormatException) { continue; }
            var (size, files, age) = (BinSize().Match(row.Value), BinFiles().Match(row.Value), BinAge().Match(row.Value));
            if (!name.Success || id.Length == 0) continue;
            double bytes = size.Success ? double.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture) * Math.Pow(1024, " KMGT".IndexOf(size.Groups[2].Value.Length == 2 ? size.Groups[2].Value[0] : ' ')) : 0;
            int n = age.Success ? int.Parse(age.Groups[1].Value) : 0;
            var date = age.Groups[2].Value switch { "minute" => now.AddMinutes(-n), "hour" => now.AddHours(-n), "day" => now.AddDays(-n), "month" => now.AddMonths(-n), "year" => now.AddYears(-n), _ => now };
            string Link(Regex r) => Uri.UnescapeDataString(WebUtility.HtmlDecode(r.Match(row.Value).Groups[1].Value));
            items.Add(new(id, WebUtility.HtmlDecode(name.Groups[2].Value), Link(BinPoster()), date, (long)bytes, files.Success ? int.Parse(files.Groups[1].Value) : 0, files.Groups[2].Success, Link(BinGroup()),
                engine.Name, [BinNzb(engine.Base, id), IndexNzb(Site(EngineKind.NzbIndex), id)]));
        }
        return new(engine.Name, items, -1, items.Count >= PageSize ? page + 1 : -1);
    }

    /// <summary>The message of a Newznab error answer.</summary>
    private static string? NewznabError(string xml)
    {
        try { return XDocument.Parse(xml).Root is { Name.LocalName: "error" } e ? $"{e.Attribute("description")?.Value ?? "error"} (code {e.Attribute("code")?.Value})" : null; }
        catch (XmlException) { return null; }
    }

    public static SiteResults ReadNewznab(string xml, SearchEngine engine, int offset)
    {
        if (NewznabError(xml) is { } error) throw new InvalidDataException(error);
        var root = XDocument.Parse(xml).Root!;
        if (root.Name.LocalName != "rss") throw new InvalidDataException("this is not a Newznab interface");
        var items = new List<SiteResult>();
        foreach (var item in root.Descendants("item"))
        {
            string Tag(string name) => item.Element(name)?.Value.Trim() ?? "";
            string Attr(string name) => string.Join(", ", item.Elements().Where(a => a.Name.LocalName == "attr" && string.Equals((string?)a.Attribute("name"), name, StringComparison.OrdinalIgnoreCase)).Select(a => ((string?)a.Attribute("value") ?? "").Trim()).Where(v => v.Length > 0));
            var file = item.Element("enclosure");
            string nzb = (string?)file?.Attribute("url") ?? Tag("link"), id = Attr("guid") is { Length: > 0 } g ? g : Tag("guid") is { Length: > 0 } t ? t : nzb;
            if (nzb.Length == 0) continue;
            long size = long.TryParse(Attr("size"), out long s) || long.TryParse((string?)file?.Attribute("length"), out s) ? s : 0;
            var date = HeaderPool.ParseDate(Attr("usenetdate")) ?? HeaderPool.ParseDate(Tag("pubDate")) ?? DateTime.UtcNow;
            items.Add(new(id, Tag("title"), Attr("poster"), date, size, int.TryParse(Attr("files"), out int n) ? n : 0, null, Attr("group"), engine.Name, [nzb]));
        }
        var response = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "response");
        int total = int.TryParse((string?)response?.Attribute("total"), out int all) ? all : -1;
        // An indexer can send fewer than the 100 asked for, so the next request starts after what really came.
        int got = root.Descendants("item").Count(), next = offset + got;
        return new(engine.Name, items, total, got > 0 && (total >= 0 ? next < total : got >= PageSize) ? next : -1);
    }
}
