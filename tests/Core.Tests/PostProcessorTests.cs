using System.Diagnostics;
using NzbLeecher.Core;
using Xunit;

namespace Core.Tests;

/// <summary>Real RAR and PAR2 sets through the whole chain. Creating them needs WinRAR on the build machine.</summary>
public sealed class PostProcessorTests : IDisposable
{
    private const string Rar = @"C:\Program Files\WinRAR\Rar.exe";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nzbp-" + Guid.NewGuid().ToString("N"));
    private readonly FakeNntpServer _server = new();
    private readonly byte[] _movie = new byte[600_000];

    public PostProcessorTests() { Directory.CreateDirectory(_dir); new Random(1).NextBytes(_movie); }
    public void Dispose() { _server.Dispose(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private async Task<NzbJob> Post(string? rarPassword = null, bool obfuscate = false, string encrypt = "-hp", string format = "-ma5")
    {
        string src = Path.Combine(_dir, "src");
        Directory.CreateDirectory(src);
        File.WriteAllBytes(Path.Combine(src, "movie.mkv"), _movie);
        var psi = new ProcessStartInfo(Rar) { WorkingDirectory = src, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "a", "-m0", "-v100k", "-ep" }) psi.ArgumentList.Add(a);
        if (rarPassword is not null) { psi.ArgumentList.Add(encrypt + rarPassword); psi.ArgumentList.Add(format); }
        psi.ArgumentList.Add("set.rar"); psi.ArgumentList.Add("movie.mkv");
        using (var p = Process.Start(psi)!) { await p.StandardOutput.ReadToEndAsync(); await p.WaitForExitAsync(); Assert.Equal(0, p.ExitCode); }
        var volumes = Directory.GetFiles(src, "set.part*.rar").Order().ToArray();
        Assert.True(volumes.Length >= 6);
        var (code, output) = await Tools.RunAsync("par2.exe", ["c", "-s5000", "-c40", "-n4", "-B" + src, "--", Path.Combine(src, "set.par2"), .. volumes], src, null, default);
        Assert.True(code == 0, output);

        int n = 0;
        var files = Directory.GetFiles(src).Where(f => !f.EndsWith(".mkv")).Order()
            .Select(f => _server.Post(obfuscate && f.EndsWith(".rar") ? $"x{n++:D3}.bin" : Path.GetFileName(f), File.ReadAllBytes(f)));
        return NzbParser.Parse("<nzb>" + string.Concat(files) + "</nzb>", "job");
    }

    private async Task<(NzbJob, PostProcessor)> Run(NzbJob job, string[] saved, Func<PostProcessor, NzbJob, Task>? then = null, PostOptions? options = null)
    {
        using var store = new QueueStore(Path.Combine(_dir, "q.db"));
        await using var engine = new DownloadEngine(new ServerSettings
        { Host = "127.0.0.1", Port = _server.Port, UseTls = false, User = "u", Password = "secret", Connections = 6, IdleTimeout = TimeSpan.FromSeconds(2) }, store);
        await using var post = new PostProcessor(engine, () => saved, () => options ?? new PostOptions());
        engine.Add(job, Path.Combine(_dir, "out"));
        engine.Start();
        post.Start();
        await Settle(job);
        if (then is not null) { await then(post, job); await Settle(job); }
        return (job, post);
    }

    private static async Task Settle(NzbJob job)
    {
        var w = Stopwatch.StartNew();
        while (job.Stage < JobStage.Done) { Assert.True(w.Elapsed.TotalSeconds < 40, $"stuck in {job.Stage}: {job.Message}"); await Task.Delay(20); }
    }

    private void AssertUnpacked(NzbJob job)
    {
        Assert.True(job.Stage == JobStage.Done, $"{job.Stage}: {job.Message}");
        Assert.Equal(["movie.mkv"], Directory.GetFileSystemEntries(job.Folder).Select(Path.GetFileName));
        Assert.Equal(_movie, File.ReadAllBytes(Path.Combine(job.Folder, "movie.mkv")));
    }

    [Fact]
    public async Task Downloaded_tar_gz_is_unpacked_and_removed()
    {
        var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true))
        using (var tar = new System.Formats.Tar.TarWriter(gz))
            tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "movie.mkv") { DataStream = new MemoryStream(_movie) });
        var (job, _) = await Run(NzbParser.Parse("<nzb>" + _server.Post("set.tar.gz", ms.ToArray()) + "</nzb>", "job"), [], options: new PostOptions { DeleteArchives = true });
        AssertUnpacked(job);
    }

    [Fact]
    public async Task Intact_set_unpacks_without_running_par2()
    {
        var (job, post) = await Run(await Post(), []);
        AssertUnpacked(job);
        Assert.Equal(0, post.Par2Runs);
        Assert.Contains(job.Files, f => f.Deferred); // recovery volumes were never fetched
    }

    [Fact]
    public async Task Obfuscated_names_are_restored_without_running_par2()
    {
        var (job, post) = await Run(await Post(obfuscate: true), []);
        AssertUnpacked(job);
        Assert.Equal(0, post.Par2Runs);
    }

    [Fact]
    public async Task Missing_articles_are_repaired_with_only_the_needed_volumes()
    {
        var nzb = await Post();
        foreach (int p in new[] { 3, 9 }) _server.Faults[$"set.part2.rar.{p}@test"] = (Fault.Missing, 99);
        var (job, post) = await Run(nzb, []);
        AssertUnpacked(job);
        Assert.Equal(1, post.Par2Runs);
        Assert.Contains(job.Files, f => f.Deferred);
    }

    [Fact]
    public async Task Archives_and_par2_files_can_be_kept()
    {
        var nzb = await Post();
        _server.Faults["set.part2.rar.3@test"] = (Fault.Missing, 99);
        var (job, _) = await Run(nzb, [], options: new PostOptions(true, false, false));
        Assert.Equal(JobStage.Done, job.Stage);
        var names = Directory.GetFiles(job.Folder).Select(f => Path.GetFileName(f)!).ToList();
        Assert.Contains("movie.mkv", names);
        Assert.Contains("set.par2", names);
        Assert.True(names.Count(f => f.EndsWith(".rar")) >= 6);
        Assert.DoesNotContain(names, f => f.EndsWith(".1"));
    }

    [Fact]
    public async Task Unpacking_can_be_switched_off()
    {
        var (job, _) = await Run(await Post(), [], options: new PostOptions(false));
        Assert.Equal(JobStage.Done, job.Stage);
        Assert.False(File.Exists(Path.Combine(job.Folder, "movie.mkv")));
        Assert.True(Directory.GetFiles(job.Folder, "*.rar").Length >= 6);
    }

    [Fact]
    public async Task Too_much_damage_is_reported()
    {
        var nzb = await Post();
        foreach (var id in _server.Articles.Keys.Where(k => k.StartsWith("set.part2.rar") || k.StartsWith("set.part3.rar"))) // fewer than 50 articles: with more the download is given up before
            _server.Faults[id] = (Fault.Missing, 99);
        var (job, _) = await Run(nzb, []);
        Assert.Equal(JobStage.Failed, job.Stage);
        Assert.Contains("recovery blocks short", job.Message);
    }

    [Fact]
    public async Task Saved_password_opens_an_encrypted_set()
    {
        var (job, _) = await Run(await Post("ge heim$1"), ["falsch", "ge heim$1"]);
        AssertUnpacked(job);
        Assert.Equal("ge heim$1", job.Password);
    }

    [Theory]
    [InlineData("-hp", false, "-ma5")]
    [InlineData("-p", false, "-ma5")]
    [InlineData("-hp", true, "-ma5")]
    [InlineData("-hp", false, "-ma4")]
    public async Task Unknown_password_stops_the_download_after_the_first_volume(string encrypt, bool obfuscate, string format)
    {
        var nzb = await Post("geheim", obfuscate, encrypt, format);
        _server.DelayMs = 30;
        var (job, _) = await Run(nzb, ["falsch"], async (post, j) =>
        {
            Assert.Equal((JobStage.NeedsPassword, true, false), (j.Stage, j.Paused, j.DownloadFinished));
            Assert.Contains("(1 tried)", j.Message);
            await Task.Delay(300);
            Assert.True(j.Files.Count(f => f.Finished) < j.Files.Count(f => !f.Deferred));
            post.Retry(j); // still unknown
            await Task.Delay(700);
            Assert.Equal((JobStage.NeedsPassword, true), (j.Stage, j.Paused));
            post.Retry(j, "geheim");
            while (j.Stage == JobStage.NeedsPassword) await Task.Delay(20);
        });
        AssertUnpacked(job);
    }

    /// <summary>UnRAR says "wrong password" for a RAR4 file that goes on in the next volume, also when the password is right.</summary>
    [Theory]
    [InlineData("-hp", "-ma4")]
    [InlineData("-p", "-ma4")]
    [InlineData("-hp", "-ma5")]
    [InlineData("-p", "-ma5")]
    public async Task The_right_password_does_not_stop_the_download(string encrypt, string format)
    {
        var nzb = await Post("geheim", false, encrypt, format);
        nzb.Password = "geheim";
        _server.DelayMs = 30;
        var (job, _) = await Run(nzb, ["falsch"]);
        Assert.True(job.DownloadFinished, job.Message);
        AssertUnpacked(job);
    }

    [Fact]
    public async Task Resume_downloads_without_the_password()
    {
        var nzb = await Post("geheim");
        _server.DelayMs = 30;
        using var store = new QueueStore(Path.Combine(_dir, "q.db"));
        await using var engine = new DownloadEngine(new ServerSettings { Host = "127.0.0.1", Port = _server.Port, UseTls = false, User = "u", Password = "secret", Connections = 6 }, store);
        await using var post = new PostProcessor(engine, () => []);
        engine.Add(nzb, Path.Combine(_dir, "out")); engine.Start(); post.Start();
        await Settle(nzb);
        Assert.False(nzb.DownloadFinished);
        engine.SetPaused(nzb, false);
        await Settle(nzb);
        Assert.Equal((JobStage.NeedsPassword, true), (nzb.Stage, nzb.DownloadFinished));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_early_check_never_stops_a_good_or_unclear_download(bool damaged)
    {
        var nzb = await Post(damaged ? "geheim" : null);
        if (damaged) _server.Faults["set.part1.rar.2@test"] = (Fault.Missing, 99); // cannot be checked, repaired at the end
        _server.DelayMs = 10;
        var (job, _) = await Run(nzb, damaged ? ["falsch", "geheim"] : []);
        AssertUnpacked(job);
    }

    [Fact]
    public async Task The_early_check_can_be_switched_off()
    {
        var nzb = await Post("geheim");
        _server.DelayMs = 30;
        var (job, _) = await Run(nzb, [], options: new PostOptions(CheckPassword: false));
        Assert.Equal((JobStage.NeedsPassword, true), (job.Stage, job.DownloadFinished));
    }

    [Theory]
    [InlineData("a.nfo b.part02.rar b.part01.rar sample.rar", "b.part01.rar")]
    [InlineData("b.r00 b.r01 b.rar", "b.rar")]
    [InlineData("b.part10.rar b.part2.rar b.part1.rar", "b.part1.rar")]
    [InlineData("b.par2 x1 x2", "x1")]
    public void The_first_volume_of_the_largest_archive_is_found(string names, string first)
    {
        var files = names.Split(' ').Select((n, i) => new NzbFile { Index = i, Subject = "", Name = n, Segments = [new Segment(1, n.StartsWith("b.") ? 1000 : 10, $"{i}@x")] }).ToList();
        Assert.Equal(first, Unpacker.FirstVolume(files)!.Name);
    }

    [Fact]
    public async Task Unknown_password_asks_and_continues_after_the_answer()
    {
        var (job, _) = await Run(await Post("geheim"), ["falsch"], (post, j) =>
        {
            Assert.Equal(JobStage.NeedsPassword, j.Stage);
            Assert.True(Directory.GetFiles(j.Folder, "*.rar").Length >= 6);
            j.Stage = JobStage.Downloading;
            post.Retry(j, "geheim");
            return Task.CompletedTask;
        });
        AssertUnpacked(job);
    }
}
