using System.Security.Cryptography;
using NzbLeecher.Core;
using Xunit;

namespace Core.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nzbl-" + Guid.NewGuid().ToString("N"));
    private readonly FakeNntpServer _server = new();
    private string Db => Path.Combine(_dir, "queue.db");
    public EngineTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { _server.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private ServerSettings Settings(int connections = 6) => new()
    { Host = "127.0.0.1", Port = _server.Port, UseTls = false, User = "u", Password = "secret", Connections = connections, IdleTimeout = TimeSpan.FromSeconds(1) };
    private static byte[] Data(int size, int seed) { var b = new byte[size]; new Random(seed).NextBytes(b); return b; }
    private static NzbJob Job(params string[] files) => NzbParser.Parse("<nzb xmlns=\"http://www.newzbin.com/DTD/2003/nzb\">" + string.Concat(files) + "</nzb>", "job");

    private static async Task Run(DownloadEngine engine, NzbJob job, int seconds = 30)
    {
        var done = new TaskCompletionSource();
        engine.JobDownloaded += j => { if (j.Id == job.Id) done.TrySetResult(); };
        engine.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(seconds));
    }

    [Fact]
    public async Task Intact_files_arrive_with_their_hash()
    {
        var a = Data(123_457, 1); var b = Data(5000, 2);
        var job = Job(_server.Post("a.bin", a), _server.Post("b.bin", b));
        using var store = new QueueStore(Db);
        await using var engine = new DownloadEngine(Settings(), store);
        engine.Add(job, _dir);
        await Run(engine, job);
        Assert.Equal(a, File.ReadAllBytes(job.Files[0].FinalPath!));
        Assert.Equal(b, File.ReadAllBytes(job.Files[1].FinalPath!));
        Assert.Equal(MD5.HashData(a), job.Files[0].Md5);
    }

    [Theory]
    [InlineData("holiday pictures 01 (1/2)", "My holiday 01.jpg")] // no name in the subject
    [InlineData("example.tv - My holiday 01.jpg yEnc (1/2)", "My holiday 01.jpg")] // only its end is recognised
    [InlineData("&quot;clear.jpg&quot; yEnc (1/2)", "clear.jpg")]
    public async Task File_gets_the_name_from_the_article_when_the_subject_is_unclear(string subject, string expected)
    {
        var xml = System.Text.RegularExpressions.Regex.Replace(_server.Post("My holiday 01.jpg", Data(8000, 5)), "subject=\"[^\"]*\"", $"subject=\"{subject}\"");
        var job = Job(xml);
        using var store = new QueueStore(Db);
        await using var engine = new DownloadEngine(Settings(), store);
        engine.Add(job, _dir);
        await Run(engine, job);
        Assert.Equal(expected, Path.GetFileName(job.Files[0].FinalPath));
    }

    [Theory]
    [InlineData(Fault.Hang)]
    [InlineData(Fault.HangMidBody)]
    [InlineData(Fault.Drop)]
    [InlineData(Fault.Corrupt)]
    public async Task Last_articles_recover_without_a_restart(Fault fault)
    {
        var a = Data(100_000, 3);
        var job = Job(_server.Post("a.bin", a));
        for (int p = 17; p <= 20; p++) _server.Faults[$"a.bin.{p}@test"] = (fault, 2);
        using var store = new QueueStore(Db);
        await using var engine = new DownloadEngine(Settings(), store);
        engine.Add(job, _dir);
        await Run(engine, job);
        Assert.Equal(a, File.ReadAllBytes(job.Files[0].FinalPath!));
    }

    [Theory]
    [InlineData(Fault.Missing)]
    [InlineData(Fault.Corrupt)]
    [InlineData(Fault.Hang)]
    public async Task Permanently_bad_article_still_finishes_the_file(Fault fault)
    {
        var job = Job(_server.Post("a.bin", Data(50_000, 4)));
        _server.Faults["a.bin.10@test"] = (fault, int.MaxValue);
        using var store = new QueueStore(Db);
        await using var engine = new DownloadEngine(Settings(), store);
        engine.Add(job, _dir);
        await Run(engine, job, 60);
        Assert.Equal(1, job.Files[0].MissingCount);
        Assert.Null(job.Files[0].Md5);
    }

    [Fact]
    public async Task A_post_that_is_gone_is_given_up_early_and_can_be_retried()
    {
        var a = Data(2_000_000, 21);
        var job = Job(_server.Post("a.bin", a)); // 400 articles
        var articles = _server.Articles.ToArray();
        foreach (var x in articles.Skip(3)) _server.Articles.TryRemove(x.Key, out _);
        using var store = new QueueStore(Db);
        await using var engine = new DownloadEngine(Settings(), store);
        await using var post = new PostProcessor(engine, () => []);
        var states = System.Threading.Channels.Channel.CreateUnbounded<JobStage>();
        post.Changed += j => states.Writer.TryWrite(j.Stage);
        async Task Until(JobStage stage) { using var limit = new CancellationTokenSource(20_000); while (await states.Reader.ReadAsync(limit.Token) != stage) { } }
        engine.Add(job, _dir);
        engine.Start(); post.Start();
        await Until(JobStage.Failed);
        Assert.StartsWith("Not on your servers", job.Message);
        Assert.InRange(job.Files[0].MissingCount, 41, 80); // not all 400 were asked for
        Assert.Equal(JobStage.Failed, Assert.Single(store.Load()).Stage);

        foreach (var x in articles) _server.Articles[x.Key] = x.Value;
        post.Retry(job);
        await Until(JobStage.Done);
        Assert.Equal(a, File.ReadAllBytes(job.Files[0].FinalPath!));
    }

    [Fact]
    public async Task Retry_completes_a_file_that_was_finished_with_gaps()
    {
        var a = Data(100_000, 22);
        var job = Job(_server.Post("a.bin", a));
        _server.Faults["a.bin.7@test"] = (Fault.Missing, 1);
        using var store = new QueueStore(Db);
        await using var engine = new DownloadEngine(Settings(), store);
        await using var post = new PostProcessor(engine, () => []);
        var failed = new TaskCompletionSource(); var done = new TaskCompletionSource();
        post.Changed += j => { if (j.Stage == JobStage.Failed) failed.TrySetResult(); if (j.Stage == JobStage.Done) done.TrySetResult(); };
        engine.Add(job, _dir);
        engine.Start(); post.Start();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        post.Retry(job);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(a, File.ReadAllBytes(job.Files[0].FinalPath!));
        Assert.Equal(MD5.HashData(a), job.Files[0].Md5);
        Assert.False(File.Exists(Path.Combine(job.Folder, "a (2).bin")));
    }

    [Fact]
    public async Task Backup_server_is_asked_only_for_missing_articles()
    {
        using var backup = new FakeNntpServer();
        var a = Data(100_000, 11);
        var job = Job(_server.Post("a.bin", a));
        backup.Post("a.bin", a);
        _server.Faults["a.bin.7@test"] = (Fault.Missing, 99);
        using var store = new QueueStore(Db);
        await using var engine = new DownloadEngine([Settings(), Settings(2) with { Port = backup.Port }], store);
        engine.Add(job, _dir);
        await Run(engine, job);
        Assert.Equal(a, File.ReadAllBytes(job.Files[0].FinalPath!));
        Assert.Equal(["a.bin.7@test"], backup.Served.Keys);
        Assert.All(engine.ServerMeters, m => Assert.True(m.TotalBytes > 5000)); // the speed of each server in the bot list
        Assert.True(engine.ServerMeters[0].TotalBytes > 5 * engine.ServerMeters[1].TotalBytes);
        Assert.Equal(engine.Meter.TotalBytes, engine.ServerMeters.Sum(m => m.TotalBytes));
    }

    [Fact]
    public async Task Unusable_backup_server_does_not_block_the_download()
    {
        using var backup = new FakeNntpServer();
        var job = Job(_server.Post("a.bin", Data(100_000, 12)));
        _server.Faults["a.bin.7@test"] = (Fault.Missing, 99);
        using var store = new QueueStore(Db);
        await using var engine = new DownloadEngine([Settings(), Settings(2) with { Port = backup.Port, Password = "wrong" }], store);
        engine.Add(job, _dir);
        await Run(engine, job, 40);
        Assert.Equal(1, job.Files[0].MissingCount);
    }

    [Fact]
    public async Task Resume_does_not_fetch_finished_articles_again()
    {
        var a = Data(500_000, 5);
        var job = Job(_server.Post("a.bin", a));
        _server.DelayMs = 20;
        using (var store = new QueueStore(Db))
        {
            await using var engine = new DownloadEngine(Settings(2), store);
            engine.Add(job, _dir);
            engine.Start();
            while (job.Files[0].DoneBytes < 200_000) await Task.Delay(5);
        }
        int before = _server.Served.Count;
        using (var store = new QueueStore(Db))
        {
            await using var engine = new DownloadEngine(Settings(2), store);
            var loaded = engine.Jobs.Single();
            Assert.True(loaded.Files[0].DoneBytes >= 200_000);
            await Run(engine, loaded);
            Assert.Equal(a, File.ReadAllBytes(loaded.Files[0].FinalPath!));
            Assert.Equal(MD5.HashData(a), loaded.Files[0].Md5);
        }
        Assert.True(before < 100);
        Assert.True(_server.Served.Values.Count(n => n > 1) <= 2, "only articles in flight at the stop may repeat");
    }

    [Fact]
    public async Task Crash_before_the_completion_step_is_finished_at_start()
    {
        var a = Data(20_000, 6);
        var job = Job(_server.Post("a.bin", a));
        job.Folder = Path.Combine(_dir, "job");
        Directory.CreateDirectory(job.Folder);
        File.WriteAllBytes(Path.Combine(job.Folder, "0000.part"), a);
        for (int i = 0; i < 4; i++) { var s = job.Files[0].Segments[i]; s.State = SegmentState.Done; s.Offset = i * 5000; s.Length = 5000; }
        using var store = new QueueStore(Db);
        store.Add(job);
        await using var engine = new DownloadEngine(Settings(), store);
        await Run(engine, job);
        Assert.Empty(_server.Served);
        Assert.Equal(a, File.ReadAllBytes(engine.Jobs[0].Files[0].FinalPath!));
    }

    [Fact]
    public async Task Recovery_volumes_wait_until_released()
    {
        var job = Job(_server.Post("a.bin", Data(9000, 7)), _server.Post("a.par2", Data(900, 8)), _server.Post("a.vol0+1.par2", Data(9000, 9)));
        using var store = new QueueStore(Db);
        await using var engine = new DownloadEngine(Settings(), store);
        engine.Add(job, _dir);
        await Run(engine, job);
        Assert.False(job.Files[2].Finished);
        var again = new TaskCompletionSource();
        engine.JobDownloaded += _ => again.TrySetResult();
        engine.Release(job, job.Files);
        await again.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(job.Files[2].Finished);
    }
}

public sealed class ParserTests
{
    private const string File1 = "<file subject=\"x &quot;..\\..\\evil.exe&quot; yEnc\"><segments><segment bytes=\"1\" number=\"1\">a@b</segment></segments></file>";

    [Fact]
    public void Password_comes_from_metadata_and_is_not_stored_in_clear()
    {
        string db = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var job = NzbParser.Parse("<nzb><head><meta type=\"password\">geheim123</meta></head>" + File1 + "</nzb>", "n");
        Assert.Equal("geheim123", job.Password);
        using (var s = new QueueStore(db)) s.Add(job);
        using (var s = new QueueStore(db)) Assert.Equal("geheim123", s.Load().Single().Password);
        Assert.DoesNotContain("geheim123", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(db)));
        File.Delete(db);
    }

    [Fact]
    public void Queue_of_version_02_is_upgraded()
    {
        string db = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        using (var s = new QueueStore(db)) s.Add(NzbParser.Parse("<nzb>" + File1 + "</nzb>", "old"));
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        { c.Open(); using var x = c.CreateCommand(); x.CommandText = "ALTER TABLE jobs DROP COLUMN nzbpath"; x.ExecuteNonQuery(); }
        using (var s = new QueueStore(db)) Assert.Equal("old", s.Load().Single().Name);
        File.Delete(db);
    }

    [Fact]
    public void Password_comes_from_the_file_name()
    {
        var job = NzbParser.Parse("<nzb>" + File1 + "</nzb>", "Name {{pw}}");
        Assert.Equal(("Name", "pw"), (job.Name, job.Password));
    }

    [Fact]
    public void File_names_cannot_leave_the_folder() =>
        Assert.Equal("evil.exe", NzbParser.Parse("<nzb>" + File1 + "</nzb>", "n").Files[0].Name);

    [Fact]
    public void Decoder_handles_every_byte_value_and_leading_dots()
    {
        var data = Enumerable.Range(0, 4096).Select(i => (byte)(i % 256)).Concat(Enumerable.Repeat((byte)('.' - 42), 1000)).ToArray();
        var body = FakeNntpServer.Encode("a", data, 0, data.Length, 1, 1);
        var part = YEnc.Decode(body.AsSpan(0, body.Length - 3));
        Assert.Equal(data, body[..part.Length]);
    }
}
