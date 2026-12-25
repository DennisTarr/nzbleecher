// Usage: Demo bench <dir> [GB]      speed of the engine against the local server
//        Demo serve <dir> <files..> posts the files, writes demo.nzb and settings.json, serves until killed
using System.Diagnostics;
using System.Text.Json;
using Core.Tests;
using NzbLeecher.Core;

if (args[0] == "headers")
{   // Demo headers <folder> <group> <count> [connections]: group list and headers from the first server of the real settings
    using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "nzbleecher", "settings.json")));
    var s = doc.RootElement.GetProperty("Servers")[0];
    var secret = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(s.GetProperty("PasswordProtected").GetString()!), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
    var settings = new ServerSettings
    {
        Host = s.GetProperty("Host").GetString()!, Port = s.GetProperty("Port").GetInt32(), UseTls = s.GetProperty("UseTls").GetBoolean(), User = s.GetProperty("User").GetString()!,
        Password = System.Text.Encoding.UTF8.GetString(secret), Connections = args.Length > 4 ? int.Parse(args[4]) : 6, IdleTimeout = TimeSpan.FromSeconds(30),
    };
    var w = Stopwatch.StartNew();
    using (var c = new NntpConnection(settings, new SpeedMeter()))
    {
        await c.ConnectAsync(default);
        var list = await c.ListGroupsAsync(default);
        await c.CloseAsync();
        Console.WriteLine($"{list.Count:N0} groups in {w.Elapsed.TotalSeconds:0.0} s, largest: {string.Join(", ", list.OrderByDescending(g => g.Articles).Take(3).Select(g => $"{g.Name} {g.Articles:N0}"))}");
        w.Restart();
        using var g = new GroupList(Path.Combine(args[1], "groups.db"));
        g.Replace(list);
        Console.WriteLine($"stored in {w.Elapsed.TotalSeconds:0.0} s");
    }
    w.Restart();
    using var store = new HeaderStore(args[1], args[2]);
    long shown = 0;
    long n = await new GroupUpdate(settings, new SpeedMeter(), store, args[2]) { Log = m => Console.WriteLine($"  {w.Elapsed.TotalSeconds:0.0} s: {m}"), Progress = (d, t) => { if (w.ElapsedMilliseconds - shown > 3000) { shown = w.ElapsedMilliseconds; Console.WriteLine($"  {shown / 1000} s: {d:N0} of {t:N0}"); } } }.RunAsync(FetchKind.LastHeaders, long.Parse(args[3]), default);
    Console.WriteLine($"{n:N0} headers in {w.Elapsed.TotalSeconds:0.0} s, database {new FileInfo(HeaderStore.PathOf(args[1], args[2])).Length >> 20} MB");
    w.Restart();
    var sets = store.LoadSets();
    Console.WriteLine($"{sets.Count:N0} posts loaded in {w.Elapsed.TotalSeconds:0.00} s: {sets.Count(p => p.Text):N0} topics, {sets.Count(p => p.Parts == 1 && !p.Text):N0} single articles, {sets.Count(p => p.Files > 1):N0} with several files, {sets.Count(p => p.Complete >= 1):N0} complete");
    foreach (var p in sets.Where(p => p.Files > 1).Take(4)) Console.WriteLine($"  {p.Files}/{p.FilesTotal} files, {p.Complete:P0}, name length {p.Name.Length}, {p.Bytes >> 20} MB");
    return;
}
if (args[0] == "scale")
{   // Demo scale <folder> <million headers> <articles per file> <files per post>: how storing and loading behave in large groups
    long total = (long)(double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) * 1e6), mark = total / 8;
    int parts = int.Parse(args[3]), perPost = int.Parse(args[4]);
    var begin = DateTime.UtcNow.AddDays(-100);
    using var s = new HeaderStore(args[1], $"scale{parts}x{perPost}");
    var w = Stopwatch.StartNew(); double add = 0, lastAdd = 0; long lastN = 0;
    const int batch = 60_000;
    // two posts are uploaded at the same time and their articles are mixed, so files stay open across batches
    for (long n = 0; n < total; n += batch)
    {
        var lines = new List<HeaderLine>(batch);
        for (long i = n; i < n + batch; i++)
        {
            long lane = i % 2, k = i / 2, file = k / parts, post = file / perPost * 2 + lane;
            lines.Add(HeaderLine.Create(parts == 1 && perPost == 1 ? $"Topic number {post} about something" : $"Some upload {post} - [{file % perPost + 1:00}/{perPost}] - \"Some.upload.{post}.part{file % perPost + 1:000}.rar\" yEnc ({k % parts + 1}/{parts})",
                $"poster{post % 50} <p@test>", begin.AddSeconds(i / 10.0), $"{Guid.NewGuid():N}@news.example.com", parts == 1 ? 1500 : 740_000));
        }
        double t0 = w.Elapsed.TotalSeconds;
        s.Add(lines, "h", 1, n + batch);
        add += w.Elapsed.TotalSeconds - t0;
        if ((n + batch) / mark == n / mark && n + batch < total) continue;
        double t1 = w.Elapsed.TotalSeconds;
        var sets = s.LoadSets();
        double load = w.Elapsed.TotalSeconds - t1;
        GC.Collect();
        Console.WriteLine($"{(n + batch) / 1e6,6:0.0} M headers: storing {(n + batch - lastN) / (add - lastAdd),9:N0}/s, {s.Count().Posts,10:N0} posts, list of {sets.Count,9:N0} loads in {load:0.00} s and takes {GC.GetTotalMemory(true) >> 20,5} MB, database {new FileInfo(HeaderStore.PathOf(args[1], $"scale{parts}x{perPost}")).Length >> 20,6} MB");
        GC.KeepAlive(sets);
        (lastAdd, lastN) = (add, n + batch);
    }
    return;
}
if (args[0] == "regroup")
{   // Demo regroup <folder> <group>: opens stored headers, which combines them again when the rules changed
    var w = Stopwatch.StartNew();
    using var s = new HeaderStore(args[1], args[2]);
    Console.WriteLine($"{args[2]}: opened in {w.Elapsed.TotalSeconds:0.0} s, {s.LoadSets().Count:N0} posts, {s.LoadSets().Count(p => p.Complete >= 1):N0} complete, loaded in {Timed(() => s.LoadSets())} ms");
    static long Timed(Action a) { var t = Stopwatch.StartNew(); a(); return t.ElapsedMilliseconds; }
    return;
}
if (args[0] == "indexer")
{   // Demo indexer <port>: a Newznab indexer with 130 posts, key "secret"
    using var web = new System.Net.HttpListener();
    web.Prefixes.Add($"http://127.0.0.1:{args[1]}/");
    web.Start();
    while (true)
    {
        var c = await web.GetContextAsync();
        var q = c.Request.QueryString;
        int offset = int.TryParse(q["offset"], out int o) ? o : 0;
        string answer = q["t"] == "get" ? $"<nzb><file poster=\"p\" date=\"1798000000\" subject=\"&quot;Indexer.post.{q["id"]}.rar&quot; yEnc (1/1)\"><groups><group>a.b.x</group></groups><segments><segment bytes=\"100\" number=\"1\">{q["id"]}@x</segment></segments></file></nzb>"
            : q["apikey"] != "secret" ? "<error code=\"100\" description=\"Incorrect user credentials\"/>"
            : "<rss xmlns:newznab=\"http://www.newznab.com/DTD/2010/feeds/attributes/\"><channel><newznab:response offset=\"0\" total=\"130\"/>" + string.Concat(Enumerable.Range(offset, Math.Clamp(130 - offset, 0, 50)).Select(i =>
                $"<item><title>Indexer.post.{i}</title><guid>{i}</guid><pubDate>{DateTime.UtcNow.AddDays(-i):R}</pubDate><enclosure url=\"http://127.0.0.1:{args[1]}/api?t=get&amp;id={i}\" length=\"{i * 7000000L}\"/><newznab:attr name=\"poster\" value=\"poster{i % 3}\"/></item>")) + "</channel></rss>";
        var data = System.Text.Encoding.UTF8.GetBytes(answer);
        c.Response.OutputStream.Write(data);
        c.Response.Close();
    }
}
if (args[0] == "watch")
{   // Demo watch <words> <days>: one check of a saved search on NZBIndex, nothing is saved or downloaded
    var search = new SavedSearch { Words = args[1], Start = DateTime.UtcNow.AddDays(-double.Parse(args[2])) };
    using var web = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
    var (found, errors) = await search.CheckAsync(new SiteSearch(web), SearchEngine.Defaults[..1], new HashSet<string>(), DateTime.UtcNow, default);
    Console.WriteLine($"{found.Count} new posts, errors: {string.Join(", ", errors)}");
    foreach (var r in found.TakeLast(8)) Console.WriteLine($"{r.Date:dd.MM. HH:mm}  {r.Size >> 20,6} MB  {search.NameOf(r)}");
    var again = await search.CheckAsync(new SiteSearch(web), SearchEngine.Defaults[..1], found.Select(search.KeyOf).ToHashSet(), DateTime.UtcNow, default);
    Console.WriteLine($"second check: {again.Found.Count} new");
    return;
}
if (args[0] == "sites")
{   // Demo sites <words>: asks the search sites, nothing is saved
    var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) nzbleecher");
    // word search: both sites must list the same posts
    var one = (await new SiteSearch(http).ListAsync([SearchEngine.Defaults[0]], new(args[1]), null, default))[0];
    var two = SiteSearch.ReadBinsearch(await http.GetStringAsync("https://binsearch.info/search?max=100&q=" + Uri.EscapeDataString(args[1])), SearchEngine.Defaults[1], DateTime.UtcNow);
    Console.WriteLine($"{one.Engine}: {one.Items.Count}{one.Error} of {one.Total}; Binsearch: {two.Items.Count}, same ids: {one.Items.Select(i => i.Id).Intersect(two.Items.Select(i => i.Id)).Count()}, "
        + $"no size: {two.Items.Count(i => i.Size == 0)}, no files: {two.Items.Count(i => i.Files == 0)}, no group: {two.Items.Count(i => i.Group.Length == 0)}, complete differs: {two.Items.Count(i => one.Items.FirstOrDefault(x => x.Id == i.Id) is { } x && x.Complete != i.Complete)}, "
        + $"size differs over 2 %: {two.Items.Count(i => one.Items.FirstOrDefault(x => x.Id == i.Id) is { } x && Math.Abs(x.Size - i.Size) > x.Size * 0.02 + 1024)}, age differs over 35 days: {two.Items.Count(i => one.Items.FirstOrDefault(x => x.Id == i.Id) is { } x && Math.Abs((x.Date - i.Date).TotalDays) > 35)}");
    foreach (var site in SearchEngine.Defaults.Where(s => s.DefaultEnabled))
        try { var p = await new SiteSearch(http).SearchAsync(site, args[1], default); Console.WriteLine(p is null ? $"{site.Name}: nothing" : $"{site.Name}: {p.Files} files, {p.Segments}/{p.TotalSegments} articles, {p.Bytes / 1e6:0} MB"); }
        catch (Exception e) { Console.WriteLine($"{site.Name}: {e.Message}"); }
    return;
}
if (args[0] == "find")
{   // Demo find <link> [connections]: header search on the first server of the real settings, nothing is downloaded
    string state = "";
    using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "nzbleecher", "settings.json")));
    var s = doc.RootElement.GetProperty("Servers")[args.Length > 3 ? int.Parse(args[3]) : 0];
    var secret = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(s.GetProperty("PasswordProtected").GetString()!), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
    HeaderSearch search = null!;
    search = new HeaderSearch(new ServerSettings
    {
        Host = s.GetProperty("Host").GetString()!, Port = s.GetProperty("Port").GetInt32(), UseTls = s.GetProperty("UseTls").GetBoolean(), User = s.GetProperty("User").GetString()!,
        Password = System.Text.Encoding.UTF8.GetString(secret), Connections = args.Length > 2 ? int.Parse(args[2]) : 20,
    }, new SpeedMeter()) { Before = TimeSpan.FromHours(args.Length > 4 ? int.Parse(args[4]) : 6), FurtherBack = TimeSpan.FromDays(4), Log = Console.WriteLine, Progress = (what, part) => state = $"{what} {part:P0}" };
    var time = Stopwatch.StartNew();
    _ = Task.Run(async () => { while (true) { await Task.Delay(5000); Console.WriteLine($"{time.Elapsed.TotalSeconds:0} s: {state}, {search.HeadersRead:N0} of {search.HeadersInRange:N0}, failed {search.FailedChunks}, {search.OpenConnections} connections"); } });
    var found = await search.SearchAsync(SearchRequest.Parse(args[1]), default);
    Console.WriteLine($"{time.Elapsed.TotalSeconds:0.0} s, {search.HeadersRead:N0} of {search.HeadersInRange:N0} headers read, {search.FailedChunks} blocks failed");
    Console.WriteLine(found is null ? "not found" : $"found: {found.Files} files ({found.MissingFiles} missing), {found.Segments}/{found.TotalSegments} articles, {found.Bytes / 1e9:0.00} GB, complete: {found.Complete}");
    return;
}
string dir = Path.GetFullPath(args[1]);
Directory.CreateDirectory(dir);
using var server = new FakeNntpServer();
if (args[0] == "group")
{   // Demo group <dir> <file> : a group with the file posted between 400,000 other headers; prints the link
    string name = "Hx7" + Path.GetFileNameWithoutExtension(args[2]);
    server.Compression = true;
    server.DelayMs = 60;
    server.Post(name, File.ReadAllBytes(args[2]), 716_800);
    int parts = server.Articles.Count;
    var day = DateTime.Today.AddDays(-3);
    server.Groups["alt.binaries.demo"] = (1, 1_200_000, n =>
    {
        long k = n - 700_000;
        string subject = k >= 0 && k % 30 == 0 && k / 30 < parts ? $"[1/1] - \"{name}\" yEnc ({k / 30 + 1}/{parts})" : $"\"noise{n}\" yEnc (1/1)";
        string date = day.AddDays(-1).AddSeconds(n * 0.2).ToUniversalTime().ToString("ddd, dd MMM yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        return $"{n}\t{subject}\tdemo <d@d>\t{date} +0000\t<{(subject[0] == '[' ? $"{name}.{k / 30 + 1}@test" : n + "@n")}>\t\t716800\t5000";
    });
    var now = DateTime.UtcNow;
    string Date(long minutes) => now.AddMinutes(-minutes).ToString("ddd, dd MMM yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " +0000";
    server.Groups["alt.binaries.sets"] = (1, 900_000, n => $"{n}\tSample [{n / 40 % 12 + 1:00}/12] - \"Holiday.Pictures.{n / 480}.part{n / 40 % 12 + 1:00}.rar\" yEnc ({n % 40 + 1}/40)\tposter{n / 480 % 7} <p@test>\t{Date((900_000 - n) / 60)}\t<{n}@s>\t\t716800\t5000");
    server.Groups["de.test.text"] = (1, 400, n => $"{n}\t{(n % 4 == 0 ? "" : "Re: ")}Frage Nummer {n / 4}\tUser{n % 9} <u@test>\t{Date((400 - n) * 90)}\t<{n}@t>\t\t1500\t30");
    for (int i = 0; i < 3000; i++) server.Groups[$"alt.fake.group{i:0000}"] = (1, i * 37 + 1, n => "");
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "settings.json"), JsonSerializer.Serialize(new { Servers = new[] { new { Host = "127.0.0.1", server.Port, UseTls = false, Connections = 6, SearchConnections = 6 } }, SearchEngines = Array.Empty<string>(), DownloadFolder = Path.Combine(dir, "downloads"), MinFreeGb = 1 }));
    Console.WriteLine($"nzblnk:?t=Demo+Search&h={name}&p=demo%20pw&g=a.b.demo&d={day:dd.MM.yyyy}");
    await Task.Delay(-1);
}
if (args[0] == "bench")
{
    double gb = args.Length > 2 ? double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 2;
    var data = new byte[100 << 20];
    new Random(1).NextBytes(data);
    string file = server.Post("bench.bin", data, 716_800);
    var job = NzbParser.Parse("<nzb>" + string.Concat(Enumerable.Repeat(file, (int)(gb * 10.24))) + "</nzb>", "bench");
    using var store = new QueueStore(Path.Combine(dir, "bench.db"));
    await using var engine = new DownloadEngine(new ServerSettings { Host = "127.0.0.1", Port = server.Port, UseTls = false, Connections = 20 }, store);
    var done = new TaskCompletionSource();
    engine.JobDownloaded += _ => done.TrySetResult();
    engine.Add(job, dir);
    var cpu = Process.GetCurrentProcess().TotalProcessorTime;
    var w = Stopwatch.StartNew();
    engine.Start();
    await done.Task;
    double mb = engine.Meter.TotalBytes / 1048576.0, s = w.Elapsed.TotalSeconds;
    Console.WriteLine($"{mb:0} MB in {s:0.0} s = {mb / s:0} MB/s ({mb * 8.388608 / s:0} Mbit/s), CPU {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds / s:0.0} cores incl. server");
    Console.WriteLine($"missing articles: {job.Files.Sum(f => f.MissingCount)}, files with hash: {job.Files.Count(f => f.Md5 is not null)}/{job.Files.Count}");
    return;
}
var xml = string.Concat(args[2..].Select(f => server.Post(Path.GetFileName(f), File.ReadAllBytes(f), 716_800)));
File.WriteAllText(Path.Combine(dir, "demo.nzb"), "<nzb>" + xml + "</nzb>");
server.Faults[$"{Path.GetFileName(args[3])}.5@test"] = (Fault.Missing, 99);
server.DelayMs = 250;
using var backup = new FakeNntpServer();
foreach (var (id, body) in server.Articles) backup.Articles[id] = body;
File.WriteAllText(Path.Combine(dir, "settings.json"), JsonSerializer.Serialize(new { Host = "127.0.0.1", server.Port, UseTls = false, Connections = 12, BackupHost = "localhost", BackupPort = backup.Port, BackupUseTls = false, BackupConnections = 6, DownloadFolder = Path.Combine(dir, "downloads"), MinFreeGb = 1 }));
Console.WriteLine("ready " + server.Port);
await Task.Delay(-1);
