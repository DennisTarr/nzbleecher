using System.Globalization;
using NzbLeecher.Core;
using Xunit;

namespace Core.Tests;

public sealed class SearchTests : IDisposable
{
    private static readonly DateTime Start = new(2022, 4, 20, 0, 0, 0, DateTimeKind.Utc);
    private readonly FakeNntpServer _server = new();
    public void Dispose() => _server.Dispose();

    private static string Line(long n, string subject, double seconds) => $"{n}\t{subject}\tposter <a@b>\t{Start.AddSeconds(n * seconds).ToString("ddd, dd MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture)} +0000\t<{n}@id>\t\t700000\t5000";

    /// <summary>A group with one header per so many seconds, and a post of 20 files with 100 articles between other posts.</summary>
    private void Group(string name, double hours, HashSet<long>? missing = null, double seconds = 0.3, int spacing = 50)
    {
        long postAt = (long)(((new DateTime(2022, 4, 24, 0, 0, 0, DateTimeKind.Utc) - Start).TotalSeconds + hours * 3600) / seconds);
        _server.Groups[name] = (1, (long)(600_000 / seconds), n =>
        {
            long k = n - postAt, i = k / spacing;
            return Line(n, k >= 0 && i < 2000 && k % spacing == 0 && missing?.Contains(i) != true
                ? $"[{i / 100 + 1:00}/20] - \"SecretHeader42.part{i / 100 + 1:00}.rar\" yEnc ({i % 100 + 1}/100)" : $"\"noise{n}\" yEnc (1/1)", seconds);
        });
    }

    private HeaderSearch Search(int connections = 6) => new(new ServerSettings
    { Host = "127.0.0.1", Port = _server.Port, UseTls = false, User = "u", Password = "secret", Connections = connections, IdleTimeout = TimeSpan.FromSeconds(5) }, new SpeedMeter());
    private static SearchRequest Request(string groups) => SearchRequest.Create("secretheader42", "My title", "pw", groups, "24.04.2022");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Post_is_found_complete_after_reading_a_part_of_the_range(bool compression)
    {
        _server.Compression = compression;
        Group("alt.binaries.x", 10);
        var search = Search();
        var post = await search.SearchAsync(Request("a.b.x"), default);
        Assert.NotNull(post);
        Assert.True(post.Complete);
        Assert.Equal((20, 2000L), (post.Files, post.Segments));
        Assert.True(search.HeadersRead < search.HeadersInRange * 2 / 3, $"{search.HeadersRead} of {search.HeadersInRange}");
        var job = NzbParser.Parse(post.ToXml(), "x");
        Assert.Equal(20, job.Files.Count);
        Assert.All(job.Files, f => Assert.Equal(100, f.Segments.Length));
        Assert.Equal("SecretHeader42.part01.rar", job.Files[0].Name);
        Assert.Equal("alt.binaries.x", job.Group);
    }

    [Fact]
    public async Task Smallest_group_comes_first_and_unknown_groups_are_skipped()
    {
        Group("alt.binaries.big", 10);
        Group("alt.binaries.small", 10, seconds: 3, spacing: 5);
        var search = Search();
        var post = await search.SearchAsync(Request("a.b.big,a.b.nothere,a.b.small"), default);
        Assert.True(post!.Complete);
        Assert.True(search.HeadersRead < 60_000, $"{search.HeadersRead}");
    }

    [Fact]
    public async Task A_few_missing_articles_do_not_cause_a_full_scan()
    {
        Group("alt.binaries.x", 10, [5, 900, 1999], seconds: 0.05);
        var search = Search();
        var post = await search.SearchAsync(Request("a.b.x"), default);
        Assert.Equal(1997, post!.Segments);
        Assert.False(post.Complete);
        Assert.True(search.HeadersRead < search.HeadersInRange * 0.6);
    }

    [Fact]
    public async Task Broken_connections_do_not_lose_headers()
    {
        _server.FailOverviews = 8;
        Group("alt.binaries.x", 10);
        var search = Search();
        Assert.True((await search.SearchAsync(Request("a.b.x"), default))!.Complete);
        Assert.Equal(0, search.FailedChunks);
    }

    [Fact]
    public async Task Refused_connections_are_tried_again_while_the_others_work()
    {
        _server.RefuseLogins = 5;
        _server.DelayMs = 100;
        Group("alt.binaries.x", 10);
        int most = 0;
        HeaderSearch search = null!;
        search = new HeaderSearch(new ServerSettings { Host = "127.0.0.1", Port = _server.Port, UseTls = false, User = "u", Password = "secret", Connections = 6 }, new SpeedMeter()) { Progress = (_, _) => most = Math.Max(most, search.OpenConnections) };
        Assert.True((await search.SearchAsync(Request("a.b.x"), default))!.Complete);
        Assert.Equal(6, most);
    }

    [Fact]
    public async Task Wrong_login_ends_the_search_with_the_reason()
    {
        Group("alt.binaries.x", 10);
        var search = new HeaderSearch(new ServerSettings { Host = "127.0.0.1", Port = _server.Port, UseTls = false, User = "u", Password = "wrong", Connections = 3 }, new SpeedMeter());
        var e = await Assert.ThrowsAsync<IOException>(() => search.SearchAsync(Request("a.b.x"), default).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("481", e.Message);
    }

    [Theory]
    [InlineData(-40)]
    [InlineData(-10)] // across the border of both ranges
    public async Task Upload_before_the_date_of_the_link_is_found_further_back(double hours)
    {
        Group("alt.binaries.x", hours);
        Assert.False((await Search().SearchAsync(Request("a.b.x"), default))?.Complete ?? false);
        var search = new HeaderSearch(new ServerSettings { Host = "127.0.0.1", Port = _server.Port, UseTls = false, User = "u", Password = "secret", Connections = 6 }, new SpeedMeter()) { FurtherBack = TimeSpan.FromDays(3) };
        Assert.True((await search.SearchAsync(Request("a.b.x"), default))!.Complete);
    }

    [Fact]
    public async Task Nothing_there_reads_the_whole_range_and_returns_null()
    {
        Group("alt.binaries.x", -60);
        var search = Search();
        Assert.Null(await search.SearchAsync(Request("a.b.x"), default));
        Assert.True(search.HeadersRead >= search.HeadersInRange);
    }

    [Fact]
    public async Task Search_can_be_cancelled()
    {
        Group("alt.binaries.x", -60);
        _server.DelayMs = 50;
        using var stop = new CancellationTokenSource(600);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Search().SearchAsync(Request("a.b.x"), stop.Token));
    }

    [Theory]
    [InlineData("nzblnk:?t=A+Title%20x&h=AbCd1234&p=p%26w&g=a.b.one&g=alt.binaries.two&d=24.04.2022")]
    [InlineData("nzblnk://?h=AbCd1234&t=A%20Title%20x&g=a.b.one;alt.binaries.two&p=p%26w&d=24.04.2022")]
    public void Links_are_read(string link)
    {
        var r = SearchRequest.Parse(link);
        Assert.Equal(("AbCd1234", "A Title x", "p&w"), (r.Header, r.Title, r.Password));
        Assert.Equal(["alt.binaries.one", "alt.binaries.two"], r.Groups);
        Assert.Equal(new DateTime(2022, 4, 24), r.Date!.Value.ToLocalTime());
        Assert.False(r.ExactTime);
    }

    [Theory]
    [InlineData("nzblnk:?t=x")]
    [InlineData("http://example.com")]
    public void Bad_links_are_refused(string link) => Assert.Throws<FormatException>(() => SearchRequest.Parse(link));

    [Fact]
    public async Task Sites_are_asked_and_their_nzb_is_checked()
    {
        var source = new FoundPost("t");
        for (int i = 1; i <= 9; i++) source.Add($"[1/2] \"Head.rar\" yEnc ({i}/10)", "p", Start, $"{i}@x", 100, "g");
        var asked = new List<string>();
        var http = new HttpClient(new Handler(u =>
        {
            asked.Add(u);
            return u.Contains("/api/search") ? "{\"data\":{\"content\":[{\"id\":77}]}}" : u.EndsWith("/api/download/77.nzb") ? source.ToXml() : u.Contains("binsearch") ? "no results" : throw new HttpRequestException("down");
        }));
        var post = await new SiteSearch(http).SearchAsync(Engine("NZBIndex"), "Head", default);
        Assert.Equal((1, 1, 9L, 10L), (post!.Files, post.MissingFiles, post.Segments, post.TotalSegments));
        Assert.Null(await new SiteSearch(http).SearchAsync(Engine("Binsearch"), "Head", default));
        await Assert.ThrowsAsync<HttpRequestException>(() => new SiteSearch(http).SearchAsync(new("Page", EngineKind.WebPage, "https://x.test/?q={q}", "", "id=(.+?);", "https://x.test/{id}"), "Head", default));
    }

    private const string Index = "{\"data\":{\"content\":[{\"id\":\"342e199f\",\"name\":\"\\\"Some.rar\\\" yEnc\",\"poster\":\"a@b\",\"posted\":1795962255,\"size\":1566343387,\"fileCount\":3,\"complete\":true,\"groups\":[\"g.one\",\"g.two\"]}],\"page\":{\"size\":100,\"number\":0,\"totalElements\":137,\"totalPages\":2}}}";
    private const string Bin = "<table><tbody><tr><th></th></tr><tr><td class=\"break-keep\">1<!-- -->.</td><td></td><td><a class=\"x\" href=\"/details/MzQyZTE5OWY=\">&quot;Some.rar&quot; yEnc</a><span class=\"b\">1.5GB</span><span class=\"c\">3<!-- --> <!-- -->complete <!-- -->Files</span><a href=\"/search?poster=me@x%20y\">m</a><a href=\"/search?group=g.one\">g.one</a></td><td class=\"min-w-20\">25 days</td></tr>"
        + "<tr><td class=\"break-keep\">2<!-- -->.</td><td></td><td><a class=\"x\" href=\"/details/YWJj\">Other</a><span class=\"b\">700KB</span><span class=\"c\">1<!-- --> <!-- -->File</span></td><td class=\"min-w-20\">6 months</td></tr></tbody></table>";

    private static SearchEngine Engine(string name) => SearchEngine.Defaults.Single(e => e.Name == name);
    private static SearchEngine[] HttpDefaults => SearchEngine.Defaults.Where(e => e.DefaultEnabled).ToArray();
    private static SiteSearch Sites(Func<string, string> reply) => new(new HttpClient(new Handler(reply)));

    [Fact]
    public async Task Word_search_lists_results()
    {
        string asked = "";
        var all = await Sites(u => { asked = u; return Index; }).ListAsync(HttpDefaults, new("some words", "Name <a@b>", "a.b.x", 30), null, default);
        Assert.EndsWith("/api/search?q=some%20words&max=100&page=0&poster=a%40b&groups=alt.binaries.x&maxage=30", asked);
        var r = Assert.Single(all); // Binsearch is only the spare, NZBKing is off without an account
        Assert.Equal((137, 1, "NZBIndex", ""), (r.Total, r.Next, r.Engine, r.Error));
        var x = r.Items.Single();
        Assert.Equal(("342e199f", "\"Some.rar\" yEnc", "a@b", 1566343387L, 3, (bool?)true, "g.one, g.two"), (x.Id, x.Name, x.Poster, x.Size, x.Files, x.Complete, x.Group));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795962255).UtcDateTime, x.Date);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(30, 1)]
    public async Task Binsearch_steps_in_when_the_first_site_is_down(int days, int count)
    {
        string asked = "";
        var r = Assert.Single(await Sites(u => { asked = u; return u.Contains("nzbindex") ? throw new HttpRequestException("down") : Bin; }).ListAsync(HttpDefaults, new("some", "me", "", days), new Dictionary<string, int> { ["NZBIndex"] = 2 }, default));
        Assert.Contains("page=3&poster=me", asked);
        Assert.Equal(("Binsearch", "NZBIndex", count), (r.Engine, r.Asked, r.Items.Count));
        var first = r.Items[0];
        Assert.Equal(("342e199f", "\"Some.rar\" yEnc", "me@x y", 3, (bool?)true, "g.one", 1610612736L), (first.Id, first.Name, first.Poster, first.Files, first.Complete, first.Group, first.Size));
        Assert.Equal(25, (DateTime.UtcNow - first.Date).TotalDays, 1);
        if (count == 2) Assert.Equal(("abc", (bool?)false, 1, 716800L), (r.Items[1].Id, r.Items[1].Complete, r.Items[1].Files, r.Items[1].Size));
    }

    [Fact]
    public async Task Nzb_comes_from_the_other_site_when_the_first_fails()
    {
        var asked = new List<string>();
        var s = Sites(u => { asked.Add(u); return u.Contains("binsearch") ? "<nzb><segment/></nzb>" : "<html>busy</html>"; });
        Assert.Contains("<segment", await s.NzbAsync(SiteSearch.ReadNzbIndex(Index, Engine("NZBIndex")).Items[0], default));
        Assert.Equal(["https://nzbindex.com/api/download/342e199f.nzb", "https://binsearch.info/nzb?MzQyZTE5OWY%3D=on"], asked);
    }

    // An indexer with 130 posts that sends 50 at most
    private static string Newznab(string url)
    {
        var q = url[(url.IndexOf('?') + 1)..].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        if (q["apikey"] != "k&y") return "<?xml version=\"1.0\"?><error code=\"100\" description=\"Incorrect user credentials\"/>";
        int offset = int.Parse(q["offset"]);
        return "<?xml version=\"1.0\"?><rss version=\"2.0\" xmlns:newznab=\"http://www.newznab.com/DTD/2010/feeds/attributes/\"><channel><newznab:response offset=\"0\" total=\"130\"/>"
            + string.Concat(Enumerable.Range(offset, Math.Clamp(130 - offset, 0, 50)).Select(i => $"<item><title>Release &amp; {i}</title><guid isPermaLink=\"true\">https://idx/details/{i}</guid><pubDate>Sun, 06 Jun 2010 17:29:23 +0100</pubDate>"
                + $"<enclosure url=\"https://idx/get?id={i}&amp;r=key\" length=\"5\" type=\"application/x-nzb\"/><newznab:attr name=\"size\" value=\"4294967295\"/>"
                + (i % 2 == 0 ? $"<newznab:attr name=\"poster\" value=\"P{i % 4} &lt;p@x&gt;\"/><newznab:attr name=\"files\" value=\"7\"/><newznab:attr name=\"group\" value=\"alt.binaries.x\"/><newznab:attr name=\"usenetdate\" value=\"Tue, 22 Jun 2010 06:54:22 +0100\"/>" : "") + "</item>")) + "</channel></rss>";
    }
    private static SearchEngine Indexer(string key = "k&y", string address = "https://idx/") => new("Mine", EngineKind.Newznab, address, key);

    [Fact]
    public async Task Newznab_indexers_are_read_page_by_page()
    {
        string asked = "";
        var s = Sites(u => { asked = u; return u.Contains("//idx/get") ? "<nzb><segment/></nzb>" : Newznab(u); });
        var first = Assert.Single(await s.ListAsync([Indexer()], new("words", "", "", 9), null, default));
        Assert.StartsWith("https://idx/api?t=search&", asked);
        Assert.Contains("&maxage=9", asked);
        Assert.Equal((130, 50, 50), (first.Total, first.Next, first.Items.Count));
        var x = first.Items[0];
        Assert.Equal(("https://idx/details/0", "Release & 0", "P0 <p@x>", 4294967295L, 7, (bool?)null, "alt.binaries.x", new DateTime(2010, 6, 22, 5, 54, 22)), (x.Id, x.Name, x.Poster, x.Size, x.Files, x.Complete, x.Group, x.Date));
        Assert.Equal(new DateTime(2010, 6, 6, 16, 29, 23), first.Items[1].Date);
        var last = Assert.Single(await s.ListAsync([Indexer(), Engine("NZBIndex")], new("words"), new Dictionary<string, int> { ["Mine"] = 100 }, default));
        Assert.Equal((30, -1), (last.Items.Count, last.Next));
        Assert.Contains("<segment", await s.NzbAsync(x, default));
        Assert.Equal("https://idx/get?id=0&r=key", asked);
    }

    [Fact]
    public async Task Newznab_filters_posters_itself_and_reports_errors()
    {
        var r = Assert.Single(await Sites(Newznab).ListAsync([Indexer()], new("words", "p2"), null, default));
        Assert.Equal((12, 50, -1), (r.Items.Count, r.Next, r.Total));
        Assert.Contains("words", Assert.Single(await Sites(Newznab).ListAsync([Indexer()], new("", "p2"), null, default)).Error);
        Assert.Contains("Incorrect user credentials", Assert.Single(await Sites(Newznab).ListAsync([Indexer("wrong")], new("words"), null, default)).Error);
        Assert.Contains("Incorrect user credentials", (await Assert.ThrowsAsync<InvalidDataException>(() => Sites(Newznab).TestAsync(Indexer("wrong"), default))).Message);
        Assert.Equal("OK", await Sites(Newznab).TestAsync(Indexer(), default));
        Assert.NotEmpty(Assert.Single(await Sites(_ => "<html><br></html>").ListAsync([Indexer()], new("words"), null, default)).Error);
    }

    [Fact]
    public async Task One_failing_engine_does_not_stop_the_others()
    {
        var r = await Sites(u => u.Contains("//idx") ? throw new HttpRequestException("down") : Index).ListAsync([Indexer(), Engine("NZBIndex")], new("words"), null, default);
        Assert.Equal(["down", ""], r.Select(x => x.Error));
    }

    [Fact]
    public async Task Own_web_page_engine_finds_a_post_by_its_header()
    {
        var source = new FoundPost("t");
        source.Add("\"Head.rar\" yEnc (1/1)", "p", Start, "1@x", 100, "g");
        var asked = new List<string>();
        var e = new SearchEngine("Page", EngineKind.WebPage, "https://page/find?w={words}&h={q}", "", "id=(\\d+)", "https://page/nzb/{id}");
        Assert.Null(e.Problem());
        var post = await Sites(u => { asked.Add(u); return u.Contains("/nzb/") ? source.ToXml() : "<a href=x?id=42>"; }).SearchAsync(e, "Some.Head_x", default);
        Assert.Equal(1, post!.Files);
        Assert.Equal(["https://page/find?w=Some%20Head%20x&h=Some.Head_x", "https://page/nzb/42"], asked);
    }

    [Theory]
    [InlineData(EngineKind.Newznab, "idx.com", "", "")]
    [InlineData(EngineKind.Newznab, "ftp://idx.com", "", "")]
    [InlineData(EngineKind.WebPage, "https://p/", "(x)", "https://p/{id}")]
    [InlineData(EngineKind.WebPage, "https://p/{q}", "x", "https://p/{id}")]
    [InlineData(EngineKind.WebPage, "https://p/{q}", "(x", "https://p/{id}")]
    [InlineData(EngineKind.WebPage, "https://p/{q}", "(x)", "https://p/")]
    public void Wrong_setups_are_explained(EngineKind kind, string address, string pattern, string nzb) => Assert.NotNull(new SearchEngine("n", kind, address, "", pattern, nzb).Problem());

    [Theory]
    [InlineData("https://idx.com", "https://idx.com/api")]
    [InlineData("https://idx.com/", "https://idx.com/api")]
    [InlineData("https://idx.com/api/", "https://idx.com/api")]
    [InlineData("https://idx.com/x/api.php", "https://idx.com/x/api.php")]
    public void Newznab_address_is_completed(string address, string api) { Assert.Equal(api, Indexer("", address).Api); Assert.All(SearchEngine.Defaults, d => Assert.Null(d.Problem())); }

    // nzbking.com as seen on 2026-12-27
    private const string KingRow = "<div class='search-result'>\n<div class='search-select'><input type=\"checkbox\" name=\"nzb\" value=\"ID\"></div><div class='search-subject'>\n\n&quot;SUBJECT.rar&quot; yEnc \n\n<br>\n<a href=\"/nzb:ID/\" class=\"button\">NZB</a>\nparts: \n\n PARTS\n\nsize: 2GB\n\nfiletypes: \n\n.RAR\n\n<div id=\"ID\"></div></div>"
        + "<div class='search-poster'>\n<a href=\"/poster/Me%20%3Cme@x.y%3E\"><span class=\"__cf_email__\">[email&#160;protected]</span></a></div><div class='search-groups'>\n\na.b.hou\n\n\nalt.test\n\n...<br>4 groups</div><div class='search-age'>\n465d\n</div></div>";
    private static string KingPage(bool signedIn, params string[] rows) => (signedIn ? "<form action=\"/logout/\">" : "") + (rows.Length == 0 ? "" : "<form id=\"nzblist\"><div class='search-result'><div class='search-subject-hdr'>Subject</div></div>" + string.Concat(rows) + "</form><a href=\"/?q=x&amp;dl=1&amp;o=25\">more</a>");
    private static string Row(string id, string subject, string parts) => KingRow.Replace("ID", id.PadLeft(24, '0')).Replace("SUBJECT", subject).Replace("PARTS", parts);

    private sealed class King : HttpMessageHandler
    {
        public bool SignedIn, Broken;
        public int Tries;
        public string Password = "right one";
        public List<string> Asked = [];
        public string[] Rows = [Row("a1", "Other", "<span class=\"warning\">9/10</span>"), Row("b2", "Some.Head", "10/10")];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            string path = r.RequestUri!.PathAndQuery;
            Asked.Add(path);
            string text;
            if (path == "/signin.html") text = "<input type=\"hidden\" name=\"csrfmiddlewaretoken\" value=\"tok\">";
            else if (path == "/signin/")
            {
                Tries++;
                string form = await r.Content!.ReadAsStringAsync(ct);
                SignedIn = form.Contains("token=tok") && form.Contains("current-password=" + Password.Replace(' ', '+'));
                text = SignedIn ? "{\"ok\": true, \"status\": 0}" : "{\"ok\": false, \"status\": 2}";
            }
            else if (path.StartsWith("/nzb:"))
            {
                if (!SignedIn) return new(System.Net.HttpStatusCode.Unauthorized) { Content = new StringContent("Sign-in required") };
                text = $"<nzb><file poster=\"p\" date=\"1700000000\" subject=\"&quot;{(path.Contains("b2") ? "Some.Head" : "Other")}.rar&quot; yEnc (1/1)\"><groups><group>g</group></groups><segments><segment bytes=\"5\" number=\"1\">{path[5..].Trim('/')}@x</segment></segments></file></nzb>";
            }
            else text = Broken ? "<form action=\"/logout/\"><form id=\"nzblist\">new look" : KingPage(SignedIn, path.StartsWith("/?q=") ? Rows : []);
            return new() { Content = new StringContent(text) };
        }
    }

    private static SearchEngine KingEngine(string user, string password = "right one") => Engine("NZBKing") with { User = user, Key = password };

    [Fact]
    public async Task NzbKing_signs_in_lists_and_loads()
    {
        var site = new King();
        var used = new List<string>();
        void Note(string user) { lock (used) used.Add(user); }
        NzbKing.Used += Note;
        try
        {
            var s = new SiteSearch(new HttpClient(site));
            var r = Assert.Single(await s.ListAsync([KingEngine("lists")], new("some words -not", "me@x.y", "a.b.hou"), null, default));
            Assert.Equal(("", 2, -1, 1), (r.Error, r.Items.Count, r.Next, site.Tries));
            Assert.Contains("/?q=%22some%20words%22%20-not&gr=alt.binaries.hou", site.Asked);
            var x = r.Items[1];
            Assert.Equal(("\"Some.Head.rar\" yEnc", "Me <me@x.y>", 2L << 30, (bool?)true, "alt.binaries.hou, alt.test"), (x.Name, x.Poster, x.Size, x.Complete, x.Group));
            Assert.Equal((false, 465), (r.Items[0].Complete, (int)Math.Round((DateTime.UtcNow - x.Date).TotalDays)));
            await s.ListAsync([KingEngine("lists")], new("x"), new Dictionary<string, int> { ["NZBKing"] = 25 }, default);
            Assert.EndsWith("&o=25", site.Asked[^1]);
            Assert.Equal(1, site.Tries); // the session is kept
            site.SignedIn = false;
            Assert.Contains("<segment", await s.NzbAsync(x, default)); // and renewed
            Assert.Equal(2, site.Tries);
            Assert.Empty((await s.ListAsync([KingEngine("lists")], new("x", "nobody"), null, default))[0].Items);
            Assert.Contains("lists", used);
        }
        finally { NzbKing.Used -= Note; }
    }

    [Theory] // the site leaves the link to the next page out when a page has 24 results
    [InlineData(25, 0, 25)]
    [InlineData(25, 25, 50)]
    [InlineData(24, 50, 75)]
    [InlineData(5, 75, -1)]
    [InlineData(0, 100, -1)]
    public async Task NzbKing_goes_on_to_the_last_page(int rows, int start, int next)
    {
        var site = new King { Rows = [.. Enumerable.Range(1, rows).Select(i => Row($"{i:x}", "a", "1/1"))] };
        var r = await new SiteSearch(new HttpClient(site)).ListAsync([KingEngine("pages")], new("x"), new Dictionary<string, int> { ["NZBKing"] = start }, default);
        Assert.Equal((rows, next), (r[0].Items.Count, r[0].Next));
    }

    [Fact]
    public async Task NzbKing_takes_only_an_nzb_with_the_header()
    {
        var site = new King();
        var s = new SiteSearch(new HttpClient(site));
        var post = await s.SearchAsync(KingEngine("finds"), "some_head", default);
        Assert.Equal(1L, post!.Segments);
        Assert.DoesNotContain(site.Asked, a => a.StartsWith("/nzb:") && a.Contains("a1"));
        Assert.Null(await s.SearchAsync(KingEngine("finds"), "Unknown", default));
        site.Rows = [];
        Assert.Null(await s.SearchAsync(KingEngine("finds"), "some_head", default));
    }

    [Fact]
    public async Task NzbKing_says_what_is_wrong()
    {
        var site = new King();
        var s = new SiteSearch(new HttpClient(site));
        async Task<string> Error(SearchEngine e) => (await s.ListAsync([e], new("x"), null, default))[0].Error;
        Assert.Contains("needs a free account", await Error(Engine("NZBKing")));
        Assert.Empty(site.Asked);
        Assert.Contains("wrong, or the account has expired", await Error(KingEngine("wrong", "bad")));
        Assert.Contains("wrong, or the account has expired", await Error(KingEngine("wrong", "bad")));
        Assert.Equal(1, site.Tries); // not sent again and again
        site.Password = "bad";
        Assert.Equal("OK", await s.TestAsync(KingEngine("wrong", "bad"), default)); // Test tries again
        site.Broken = true;
        Assert.Contains("page has changed", await Error(KingEngine("wrong", "bad")));
    }

    [Fact]
    public void NzbKing_account_is_used_once_a_week()
    {
        var now = new DateTime(2026, 12, 28);
        Assert.True(NzbKing.IsDue(null, now));
        Assert.False(NzbKing.IsDue(now.AddDays(-6), now));
        Assert.True(NzbKing.IsDue(now.AddDays(-7), now));
    }

    private sealed class Handler(Func<string, string> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(new HttpResponseMessage { Content = new StringContent(reply(r.RequestUri!.AbsoluteUri)) });
    }
}
