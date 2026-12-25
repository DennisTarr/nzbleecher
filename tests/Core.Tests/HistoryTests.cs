using System.Net;
using NzbLeecher.Core;
using Xunit;

namespace Core.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nzbl").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private static NzbJob Job(string name, int files, int from = 0, int bytes = 1000) => NzbParser.Parse("<nzb>" + string.Concat(Enumerable.Range(from, files).Select(i =>
        $"<file poster=\"p\" date=\"1798000000\" subject=\"&quot;{name}.part{i}.rar&quot; yEnc (1/1)\"><groups><group>a.b.x</group></groups><segments><segment bytes=\"{bytes}\" number=\"1\">{name}{i}@x</segment></segments></file>")) + "</nzb>", name);

    [Fact]
    public void Same_articles_are_recognised_even_from_a_shorter_nzb()
    {
        var known = new KnownPosts([HistoryItem.From(Job("Some.Post", 40), DateTime.UtcNow)]);
        Assert.NotNull(known.Find(Job("Some.Post", 40)));
        Assert.NotNull(known.Find(Job("Some.Post", 36, 4)));
        Assert.Null(known.Find(Job("Other.Post", 40)));
    }

    [Theory]
    [InlineData("Some Post [1080p]", 1000, true)]
    [InlineData("some.post.1080p", 1100, true)]
    [InlineData("some.post.1080p", 0, true)]
    [InlineData("some.post.1080p", 2000, false)]
    [InlineData("some.post.720p", 1000, false)]
    public void Names_match_with_other_punctuation_and_about_the_same_size(string name, long size, bool has) =>
        Assert.Equal(has, new KnownPosts([new(1, "Some_Post_1080p", "", 1000, 1, 0, "", "", default, default, [], "")]).Has(name, size));

    [Fact]
    public void Another_episode_of_a_batch_is_not_known()
    {
        var known = new KnownPosts([new(1, "Show 01-12 Batch", "", 500 << 20, 1, 0, "", "", default, default, [], "Show - 05 [AAAA1111]")]);
        Assert.True(known.Has(Result("Show 01-12 Batch [05/12] - \"Show - 05 [AAAA1111].mkv\" yEnc")));
        Assert.True(known.Has(Result("Other title \"show.-.05.[AAAA1111].part01.rar\" yEnc")));
        Assert.False(known.Has(Result("Show 01-12 Batch [06/12] - \"Show - 06 [BBBB2222].mkv\" yEnc")));
    }

    [Fact]
    public void Finished_downloads_leave_the_queue_and_stay_in_the_history()
    {
        string path = Path.Combine(_folder, "queue.db");
        using (var s = new QueueStore(path))
        {
            var done = Job("Done", 3); var open = Job("Open", 2);
            done.Folder = "D:\\x"; open.Folder = "D:\\y";
            s.Add(done); s.Add(open);
            done.Stage = JobStage.Done;
            s.Save(done, []);
        }
        using (var s = new QueueStore(path))
        {
            s.MoveFinished();
            Assert.Equal("Open", Assert.Single(s.Load()).Name);
            var h = Assert.Single(s.LoadHistory());
            Assert.Equal(("Done", "D:\\x", 3000L, 3, "p", "a.b.x"), (h.Name, h.Folder, h.Size, h.Files, h.Poster, h.Group));
            Assert.Equal(HistoryItem.IdsOf(Job("Done", 3)), h.Ids);
            s.MoveFinished();
            Assert.Single(s.LoadHistory());
        }
    }

    [Fact]
    public void Clearing_leaves_no_names_in_the_files()
    {
        string path = Path.Combine(_folder, "queue.db");
        using var s = new QueueStore(path);
        var job = Job("VerySecretName", 200);
        s.Add(job);
        job.Stage = JobStage.Done;
        s.Save(job, []);
        s.MoveFinished();
        for (int i = 0; i < 300; i++) s.AddHistory(new(i + 100, $"VerySecretName{i}", "D:\\x", 1, 1, 0, "", "", default, DateTime.UtcNow, [1], ""));
        s.ClearHistory();
        Assert.Empty(s.LoadHistory());
        foreach (string f in Directory.GetFiles(_folder))
        {
            using var r = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var m = new MemoryStream(); r.CopyTo(m);
            Assert.Equal(-1, m.ToArray().AsSpan().IndexOf("VerySecretName"u8));
        }
    }

    // ---- saved searches ----

    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
    private static SiteResult Result(string name, long mb = 500, bool? complete = true, string poster = "Sub <a@b>", string id = "1") => new(id, name, poster, Now, mb << 20, 1, complete, "g", "E", []);

    [Theory]
    [InlineData("subsplease 1080p", "[SubsPlease] Show - 05 (1080p) [ABCD].mkv", true)]
    [InlineData("subsplease 720p", "[SubsPlease] Show - 05 (1080p) [ABCD].mkv", false)]
    [InlineData("show s01", "Show.S01E05.1080p", true)]
    [InlineData("show -dub", "Show.S01E05.Dub", false)]
    [InlineData("show -dub", "Show.Dublin.S01E05", true)]
    [InlineData("\"my show\"", "My.Show.S01", true)]
    [InlineData("\"my show\"", "My.Other.Show.S01", false)]
    [InlineData("show -\"web dl\"", "Show.WEB-DL.1080p", false)]
    [InlineData("how", "Show.S01", false)]
    public void Words_are_checked_again(string words, string name, bool matches) => Assert.Equal(matches, new SavedSearch { Words = words }.Matches(Result(name)));

    [Theory]
    [InlineData("[070/108] - \"[Sub] Show - 05 (1080p) [1213CD16].vol00+01.par2\" yEnc  1295148", false)]
    [InlineData("[1/9] - \"Show.05.nfo\" yEnc", false)]
    [InlineData("[Sub] Show (01-12) [Batch] [08/24] - \"[Sub] Show - 05 (1080p) [1213CD16].mkv\" yEnc  933399668", true)]
    public void Repair_and_info_files_are_no_match(string name, bool matches) => Assert.Equal(matches, new SavedSearch { Words = "show" }.Matches(Result(name)));

    [Fact]
    public void The_same_release_of_other_posters_has_the_same_key()
    {
        var s = new SavedSearch { Words = "show 1080p" };
        string key = s.KeyOf(Result("[Sub] Show (01-12) [Batch] [08/24] - \"[Sub] Show - 05 (1080p) [1213CD16].mkv\" yEnc  933399668"));
        Assert.Equal(key, s.KeyOf(Result("[Sub] Show - 05 (1080p) [1213CD16]", id: "2")));
        Assert.Equal(key, s.KeyOf(Result("Other title [3/9] - \"[sub].show.-.05.(1080p).[1213CD16].part01.rar\" yEnc")));
        Assert.NotEqual(key, s.KeyOf(Result("\"[Sub] Show - 05v2 (1080p) [77777777].mkv\" yEnc")));
        // the file name says nothing: the title decides
        Assert.NotEqual(s.KeyOf(Result("Show A 1080p [1/9] - \"01.rar\" yEnc")), s.KeyOf(Result("Show B 1080p [1/9] - \"01.rar\" yEnc")));
    }

    [Fact]
    public void Size_poster_and_completeness_are_checked()
    {
        var s = new SavedSearch { Words = "x", MinMb = 100, MaxMb = 1000, Poster = "Sub <a@b>" };
        Assert.True(s.Matches(Result("x")));
        Assert.True(s.Matches(Result("x", complete: null)));
        Assert.False(s.Matches(Result("x", 99)));
        Assert.False(s.Matches(Result("x", 1001)));
        Assert.False(s.Matches(Result("x", complete: false)));
        Assert.False(s.Matches(Result("x", poster: "other@b")));
    }

    private sealed class Handler(Func<string, string> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply(r.RequestUri!.AbsoluteUri)) });
    }

    private static string Page(int page, int pages, params (string Id, string Name, double DaysOld, long Size, bool Complete)[] items) => System.Text.Json.JsonSerializer.Serialize(new
    {
        data = new
        {
            content = items.Select(i => new { id = i.Id, name = i.Name, poster = "p", posted = new DateTimeOffset(Now.AddDays(-i.DaysOld)).ToUnixTimeSeconds(), size = i.Size, fileCount = 1, complete = i.Complete, groups = new[] { "g" } }),
            page = new { totalElements = 9, totalPages = pages, number = page },
        },
    });

    [Fact]
    public async Task A_check_reports_new_posts_once()
    {
        var asked = new List<string>();
        var items = new List<(string, string, double, long, bool)> { ("1", "Show 05", 0.1, 500, true), ("2", "Show 05", 0.1, 20, true), ("3", "Show 06", 0.05, 500, false), ("4", "Show 01", 9, 500, true), ("5", "Else", 0, 500, true) };
        var sites = new SiteSearch(new HttpClient(new Handler(u => { asked.Add(u); return Page(0, 5, [.. items]); })));
        var s = new SavedSearch { Words = "show", Start = Now.AddDays(-2) };
        var (found, errors) = await s.CheckAsync(sites, SearchEngine.Defaults[..1], new HashSet<string>(), Now, default);
        Assert.Equal("1", Assert.Single(found).Id); // not the small repair post, the incomplete, the old and the other one
        Assert.Empty(errors);
        Assert.Contains("maxage=3", Assert.Single(asked)); // the old post ends the paging
        Assert.Equal(Now, s.LastCheck);

        items[2] = ("3", "Show 06", 0.05, 500, true);
        (found, _) = await s.CheckAsync(sites, SearchEngine.Defaults[..1], new HashSet<string> { s.KeyOf(found[0]) }, Now.AddHours(1), default);
        Assert.Equal("3", Assert.Single(found).Id);
    }

    [Fact]
    public async Task A_failed_check_does_not_move_the_date()
    {
        var s = new SavedSearch { Words = "show", Start = Now.AddDays(-2) };
        var (found, errors) = await s.CheckAsync(new SiteSearch(new HttpClient(new Handler(_ => "busy"))), SearchEngine.Defaults[..1], new HashSet<string>(), Now, default);
        Assert.Empty(found);
        Assert.Single(errors);
        Assert.Null(s.LastCheck);
    }

    [Fact]
    public void Matches_are_kept_and_ignored_ones_lose_their_name()
    {
        string path = Path.Combine(_folder, "searches.db");
        var search = new SavedSearch();
        var m = SearchMatch.From(search, Result("SecretShow 05") with { Nzbs = ["https://idx/get?apikey=SecretKey"] });
        using (var s = new MatchStore(path)) s.Save(m);
        Assert.Equal(-1, File.ReadAllBytes(path).AsSpan().IndexOf("SecretKey"u8));
        using (var s = new MatchStore(path))
        {
            var again = Assert.Single(s.Load());
            Assert.Equal(("SecretShow 05", 500L << 20, "https://idx/get?apikey=SecretKey"), (again.Name, again.Size, again.ToResult()!.Nzbs[0]));
            s.Ignore([again]);
            Assert.Empty(s.Load());
            Assert.Contains(m.Key, s.Keys(search.Id));
            s.Prune(search.Id, Now.AddDays(1));
            Assert.Empty(s.Keys(search.Id));
        }
        Assert.Equal(-1, File.ReadAllBytes(path).AsSpan().IndexOf("SecretShow"u8));
    }
}
