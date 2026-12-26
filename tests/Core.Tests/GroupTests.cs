using System.Globalization;
using NzbLeecher.Core;
using Xunit;

namespace Core.Tests;

public sealed class GroupTests : IDisposable
{
    private const string G = "alt.binaries.x";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nzbg-" + Guid.NewGuid().ToString("N"));
    private readonly FakeNntpServer _server = new() { Compression = true };
    public void Dispose() { _server.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private ServerSettings Settings => new() { Host = "127.0.0.1", Port = _server.Port, UseTls = false, User = "u", Password = "secret", Connections = 4, IdleTimeout = TimeSpan.FromSeconds(5) };
    private GroupUpdate Update(HeaderStore s) => new(Settings, new SpeedMeter(), s, G) { FirstTime = 50_000 };
    private HeaderStore Store() => new(_dir, G);

    // Article n: file n/10 with 10 parts, 5 files are a post. One article per minute, the last one is now.
    private void Serve(long last, long first = 1)
    {
        var now = DateTime.UtcNow;
        _server.Groups[G] = (first, last, n => $"{n}\t[{n / 10 % 5 + 1}/5] - \"Post{n / 50}.part{n / 10 % 5 + 1:00}.rar\" yEnc ({n % 10 + 1}/10)\tp <a@b>\t{now.AddMinutes(n - last).ToString("ddd, dd MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture)} GMT\t<{n}@id>\t\t1000\t9");
    }

    private static HeaderLine Line(string subject, string poster = "p", string id = "x") => HeaderLine.Create(subject, poster, DateTime.UtcNow, id, 100);

    [Fact]
    public void Files_of_a_post_get_the_same_key()
    {
        string[] names = ["Movie.2026.part01.rar", "Movie.2026.part12.rar", "Movie.2026.par2", "Movie.2026.vol003+04.par2", "Movie.2026.nfo", "Movie.2026.r07", "Movie.2026.7z.001"];
        var lines = names.Select((n, i) => Line($"great stuff [{i + 1:00}/07] - \"{n}\" yEnc (3/50)")).ToList();
        Assert.Single(lines.Select(l => l.SetKey).Distinct());
        Assert.Equal(names.Length, lines.Select(l => l.FileKey).Distinct().Count());
        Assert.All(lines, l => { Assert.False(l.Text); Assert.Equal((3, 50, 7), (l.Part, l.Parts, l.Files)); Assert.Equal("great stuff - Movie.2026", l.SetName); });
        Assert.NotEqual(lines[0].SetKey, Line("great stuff [01/07] - \"Other.2026.part01.rar\" yEnc (3/50)").SetKey);
        Assert.Equal(lines[0].FileKey, Line("great stuff [01/07] - \"Movie.2026.part01.rar\" yEnc (4/50)").FileKey);
    }

    [Fact]
    public void Site_name_in_front_of_an_unquoted_file_name_is_not_the_file()
    {
        string[] names = ["Show_122410_whole1_hd.avi.027", "Show_122410_whole1_hd.avi.004", "Show_122410_whole1_hd.avi.vol007+06.PAR2"];
        var lines = names.Select((n, i) => Line($"example.tv - Something ({i + 20}/58) - {n} yEnc (01/78)")).ToList();
        Assert.Single(lines.Select(l => l.SetKey).Distinct());
        Assert.All(lines, l => Assert.Contains("Show_122410_whole1_hd", l.SetName));
        Assert.NotEqual(lines[0].SetKey, Line("example.tv - Something (20/58) - Other_hd.avi.027 yEnc (01/78)").SetKey);
        var job = NzbParser.Parse("<nzb>" + string.Concat(lines.Select((l, i) => $"<file subject=\"{l.Subject}\"><segments><segment bytes=\"1\" number=\"1\">{i}@a</segment></segments></file>")) + "</nzb>", "x");
        Assert.Equal(names, job.Files.Select(f => f.Name));
        Assert.Equal([false, false, true], job.Files.Select(f => f.IsPar2));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(12_345, true)]
    [InlineData(60_000, false)]
    public async Task Reading_a_file_decodes_it(int size, bool shown)
    {
        var data = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Smörgåsbord\r\n", size / 15 + 1)))[..size];
        if (size == 100) data = "=ybegin"u8.ToArray().Concat(data).ToArray()[..100];
        _server.Post("läs.txt", data);
        var ids = Enumerable.Range(1, (data.Length + 4999) / 5000).Select(n => $"l%C3%A4s.txt.{n}@test").ToList();
        using var c = new NntpConnection(Settings, new SpeedMeter());
        await c.ConnectAsync(default);
        var read = await ArticleContent.ReadAsync(c, ids, 20_000, default);
        Assert.Null(read!.Message);
        Assert.Equal(("läs.txt", (long)data.Length), (read.FileName, read.Size));
        Assert.Equal(shown ? data : null, read.Data);
        Assert.Equal(shown, read.AsText() is not null);
        if (ids.Count > 1) Assert.Null((await ArticleContent.ReadAsync(c, ids[..1], 20_000, default))!.Data); // a piece only
    }

    [Fact]
    public void Files_with_other_names_belong_to_the_upload_named_in_front()
    {
        string[] names = ["My Title 1218._Screen.jpg", "My Title 1218.mp4.part01.rar", "My Title 1218.mp4.vol01+2.PAR2", "1218_title-x.nfo"];
        var lines = names.Select((n, i) => Line($"My Title 1218 -  Unc - [{i:00}/99] - \"{n}\" yEnc (1/3)")).ToList();
        Assert.Single(lines.Select(l => l.SetKey).Distinct());
        Assert.All(lines, l => Assert.Equal("My Title 1218 - Unc", l.SetName));
        Assert.NotEqual(Line("(http://www.some-site.nl) [1/9] - \"First some-site.nl.part1.rar\" yEnc (1/3)").SetKey, Line("(http://www.some-site.nl) [1/9] - \"Second some-site.nl.part1.rar\" yEnc (1/3)").SetKey);
        // a general text in front does not combine different posts, nor does another number of files or another poster
        Assert.NotEqual(Line("thanks to all posters [1/9] - \"First.rar\" yEnc (1/3)").SetKey, Line("thanks to all posters [1/9] - \"Second.rar\" yEnc (1/3)").SetKey);
        Assert.NotEqual(lines[0].SetKey, Line("My Title 1218 -  Unc - [00/98] - \"My Title 1218.rar\" yEnc (1/3)").SetKey);
        Assert.NotEqual(lines[0].SetKey, Line("My Title 1218 -  Unc - [00/99] - \"My Title 1218.rar\" yEnc (1/3)", "q").SetKey);
    }

    [Theory]
    [InlineData("pack \"A book (epub).epub\" (024/421) yEnc (1/1)", 1)]
    [InlineData("[U4a] \"cover.jpg\" [01/99] - yEnc (1/1)", 1)]
    [InlineData("[U4a] \"x.part01.rar\" [01/99] - yEnc (1/1)", 1.0 / 99)]
    [InlineData("[U4a] \"x.par2\" [01/99] - yEnc (1/1)", 1.0 / 99)]
    [InlineData("pack \"A book (epub).epub\" (024/421) yEnc (1/2)", 0.5)]
    public void Single_files_of_a_pack_are_rated_by_themselves(string subject, double complete)
    {
        using var s = Store();
        s.Add([Line(subject)], "h", 1, 1);
        Assert.Equal(complete, s.LoadSets().Single().Complete, 6);
    }

    [Fact]
    public void Stored_headers_are_combined_again_after_a_change_of_the_rules()
    {
        using (var s = Store())
            s.Add(Enumerable.Range(1, 6).Select(i => Line($"Some Title [{i}/6] - \"Some.Title.{(i < 3 ? "Screen.jpg" : $"part{i}.rar")}\" yEnc ({(i < 3 ? i : 1)}/2)", id: $"{i}")), "h", 1, 6);
        // the state an older version left: every file its own post
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={HeaderStore.PathOf(_dir, G)};Pooling=False"))
        {
            db.Open();
            using var c = db.CreateCommand();
            c.CommandText = "UPDATE files SET setid=id; DELETE FROM sets; INSERT INTO sets SELECT id,subject,poster,date,1,6,have,parts,bytes,0,1 FROM files; PRAGMA user_version=0";
            c.ExecuteNonQuery();
        }
        using (var s = Store())
        {
            var set = Assert.Single(s.LoadSets());
            Assert.Equal((6, 6, 6L, 12L, 600L, true), (set.Files, set.FilesTotal, set.Have, set.Parts, set.Bytes, set.New));
            Assert.Equal(6, s.LoadFiles(set.Id).Count);
            Assert.Equal((1, 6), s.Range("h"));
        }
    }

    [Fact]
    public void Messages_are_combined_to_topics()
    {
        var a = Line("Linux question", id: "1"); var b = Line("Re: Linux question", "q", "2"); var c = Line("AW: Re: Linux question", "r", "3");
        Assert.True(a.Text && b.Text && c.Text);
        Assert.Single(new[] { a, b, c }.Select(l => l.SetKey).Distinct());
        Assert.Equal(3, new[] { a, b, c }.Select(l => l.FileKey).Distinct().Count());
        Assert.False(Line("\"x.jpg\" yEnc (1/1)").Text);
        Assert.True(Line("Meeting (1/2) notes", id: "9").Parts >= 1);
    }

    [Fact]
    public void Obfuscated_articles_are_not_stored()
    {
        var junk = HeaderLine.Create("k3J9xQ27bLmZp0RtYw81", "x", DateTime.UtcNow, "1@a", 740_000);
        var text = HeaderLine.Create("k3J9xQ27bLmZp0RtYw81", "x", DateTime.UtcNow, "2@a", 900);
        Assert.True(junk.Junk);
        Assert.False(text.Junk);
        using var s = Store();
        s.Add([junk, text], "h", 1, 2);
        Assert.Equal(1, s.LoadSets().Single().Have);
    }

    [Fact]
    public void Obfuscated_articles_are_stored_on_request()
    {
        var junk = HeaderLine.Create("k3J9xQ27bLmZp0RtYw81", "x", DateTime.UtcNow, "1@a", 740_000);
        using var s = new HeaderStore(_dir, G) { KeepJunk = true };
        s.Add([junk], "h", 1, 1);
        var set = s.LoadSets().Single();
        Assert.Equal(("k3J9xQ27bLmZp0RtYw81", false, 1L), (set.Name, set.Text, set.Have));
        Assert.Equal("1@a", NzbParser.Parse(s.Collect(set.Id, G).ToXml(), "x").Files.Single().Segments.Single().MessageId);
    }

    [Fact]
    public async Task First_update_gets_the_latest_and_the_next_only_what_is_new()
    {
        Serve(200_000);
        using var s = Store();
        Assert.Equal(50_000, await Update(s).RunAsync(FetchKind.New, 0, default));
        Assert.Equal((150_001, 200_000), s.Range("127.0.0.1"));
        var sets = s.LoadSets();
        Assert.All(sets.Skip(1).SkipLast(1), p => Assert.Equal((5, 5, 50L, 50L, true), (p.Files, p.FilesTotal, p.Have, p.Parts, p.New)));

        Serve(200_120);
        Assert.Equal(120, await Update(s).RunAsync(FetchKind.New, 0, default));
        Assert.Equal(0, await Update(s).RunAsync(FetchKind.New, 0, default));
        Assert.InRange(s.LoadSets().Count(p => p.New), 3, 4);
        Assert.Equal(50_120, s.LoadSets().Sum(p => p.Have));
    }

    [Fact]
    public async Task Going_further_back_reads_only_the_older_part()
    {
        Serve(200_000);
        using var s = Store();
        await Update(s).RunAsync(FetchKind.LastHeaders, 20_000, default);
        Assert.Equal(40_000, await Update(s).RunAsync(FetchKind.LastHeaders, 60_000, default));
        long days = await Update(s).RunAsync(FetchKind.Days, 100, default); // 144,000 articles
        Assert.InRange(days, 84_000, 105_000);
        Assert.Equal(60_000 + days, s.LoadSets().Sum(p => p.Have));
    }

    [Fact]
    public async Task Stopped_update_continues_without_holes_or_duplicates()
    {
        Serve(400_000);
        _server.DelayMs = 15;
        using (var s = Store())
        {
            using var stop = new CancellationTokenSource();
            var u = new GroupUpdate(Settings, new SpeedMeter(), s, G) { Progress = (done, _) => { if (done >= 150_000) stop.Cancel(); } };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => u.RunAsync(FetchKind.LastHeaders, 300_000, stop.Token));
            var r = s.Range("127.0.0.1")!.Value;
            Assert.Equal(r.High - r.Low + 1, s.LoadSets().Sum(p => p.Have));
            Assert.InRange(r.Low, 100_002, 399_999);
        }
        using (var s = Store())
        {
            await Update(s).RunAsync(FetchKind.LastHeaders, 300_000, default);
            Assert.Equal(300_000, s.LoadSets().Sum(p => p.Have));
        }
    }

    [Fact]
    public async Task Failed_update_keeps_what_was_read_and_the_next_one_completes_it()
    {
        Serve(200_000);
        using var s = Store();
        // From 20,000 headers on, the server drops every request.
        var u = new GroupUpdate(Settings, new SpeedMeter(), s, G) { Progress = (done, _) => { if (done == 20_000) _server.FailOverviews = int.MaxValue; } };
        await Assert.ThrowsAsync<IOException>(() => u.RunAsync(FetchKind.LastHeaders, 100_000, default));
        long kept = s.LoadSets().Sum(p => p.Have);
        Assert.InRange(kept, 20_000, 60_000);
        var r = s.Range("127.0.0.1")!.Value;
        Assert.Equal(kept, r.High - r.Low + 1);
        _server.FailOverviews = 0;
        await Update(s).RunAsync(FetchKind.LastHeaders, 100_000, default);
        Assert.Equal(100_000, s.LoadSets().Sum(p => p.Have));
    }

    [Fact]
    public async Task Hanging_requests_are_asked_again_without_losing_headers()
    {
        Serve(200_000);
        _server.HangOverviews = 3; // of 4 connections, with 60 s until the timeout
        using var s = Store();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await new GroupUpdate(Settings with { IdleTimeout = TimeSpan.FromSeconds(60) }, new SpeedMeter(), s, G).RunAsync(FetchKind.LastHeaders, 100_000, default);
        Assert.Equal(3, _server.Hung);
        Assert.Equal(100_000, s.LoadSets().Sum(p => p.Have));
        Assert.True(clock.Elapsed.TotalSeconds < 25, $"{clock.Elapsed.TotalSeconds:0} s");
    }

    [Fact]
    public async Task Catch_up_skips_everything_so_far()
    {
        Serve(200_000);
        using var s = Store();
        await Update(s).RunAsync(FetchKind.CatchUp, 0, default);
        Assert.Empty(s.LoadSets());
        Serve(200_300);
        Assert.Equal(300, await Update(s).RunAsync(FetchKind.New, 0, default));
    }

    [Fact]
    public async Task A_limited_list_has_the_newest_posts()
    {
        Serve(200_000);
        using var s = Store();
        await Update(s).RunAsync(FetchKind.LastHeaders, 5000, default);
        var all = s.LoadSets();
        Assert.Equal(all.Take(30).Select(p => p.Id), s.LoadSets(30).Select(p => p.Id));
        Assert.Equal(all.OrderByDescending(p => p.Date).Select(p => p.Date), all.Select(p => p.Date));
    }

    [Fact]
    public async Task Large_updates_ask_first()
    {
        Serve(200_000);
        using var s = Store();
        long asked = 0;
        var u = new GroupUpdate(Settings, new SpeedMeter(), s, G) { ConfirmAbove = 10_000, Confirm = n => { asked = n; return Task.FromResult(false); } };
        Assert.Equal(0, await u.RunAsync(FetchKind.LastHeaders, 30_000, default));
        Assert.Equal(30_000, asked);
        Assert.Empty(s.LoadSets());
    }

    [Fact]
    public async Task A_post_becomes_a_download()
    {
        Serve(200_000);
        using var s = Store();
        await Update(s).RunAsync(FetchKind.LastHeaders, 1000, default);
        var set = s.LoadSets().First(p => p.Have == 50);
        var job = NzbParser.Parse(s.Collect(set.Id, G).ToXml(), set.Name);
        Assert.Equal(5, job.Files.Count);
        Assert.All(job.Files, f => Assert.Equal(10, f.Segments.Length));
        Assert.Equal(G, job.Group);
        var one = s.LoadFiles(set.Id)[2];
        Assert.Single(NzbParser.Parse(s.Collect(set.Id, G, new HashSet<long> { one.Id }).ToXml(), "x").Files);
    }

    [Fact]
    public async Task Cleaning_removes_old_posts_and_they_do_not_come_back()
    {
        Serve(200_000);
        using var s = Store();
        await Update(s).RunAsync(FetchKind.LastHeaders, 20_000, default);
        Assert.True(s.DeleteOlder(DateTime.UtcNow.AddDays(-5)) > 200);
        Assert.InRange(s.LoadSets().Sum(p => p.Have), 7000, 7300);
        Assert.Equal(0, await Update(s).RunAsync(FetchKind.New, 0, default));
        s.DeleteAll();
        Assert.Empty(s.LoadSets());
        Assert.Null(s.Range("127.0.0.1"));
    }

    [Fact]
    public async Task Group_list_keeps_subscriptions()
    {
        Serve(200_000);
        using var c = new NntpConnection(Settings, new SpeedMeter());
        await c.ConnectAsync(default);
        var list = await c.ListGroupsAsync(default);
        Assert.Equal((G, 200_000L), Assert.Single(list));
        string db = Path.Combine(_dir, "groups.db");
        using (var g = new GroupList(db)) { g.Replace(list); g.Subscribe([G], true); }
        using (var g = new GroupList(db)) { g.Replace([("other", 5)]); Assert.Equal(2, g.All.Count); Assert.Equal(G, g.Subscribed.Single().Name); }
    }

    [Fact]
    public async Task Article_text_is_readable()
    {
        using var c = new NntpConnection(Settings, new SpeedMeter());
        await c.ConnectAsync(default);
        var m = MimeKit.MimeMessage.Load(new MemoryStream((await c.ArticleAsync("1@id", default))!));
        Assert.Equal("J\u00fcrgen", m.From.Mailboxes.Single().Name);
        Assert.StartsWith(".dot", m.TextBody);
        Assert.Contains("Gr\u00fc\u00dfe", m.TextBody);
    }
}
