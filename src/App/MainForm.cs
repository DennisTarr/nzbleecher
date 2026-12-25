using System.Diagnostics;
using System.IO.Pipes;
using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>Main window in the classic newsreader layout: tabs, 64 px toolbars, dense lists, graph and connections below.</summary>
public sealed partial class MainForm : Form
{
    private static readonly string Title = "nzbleecher " + Application.ProductVersion.Split('+')[0];
    private readonly AppSettings _settings = AppSettings.Load();
    private QueueStore _store = null!;
    private DownloadEngine _engine = null!;
    private PostProcessor _post = null!;

    private readonly FastList _queue = new(("Subject", 620, false), ("Size", 105, true), ("Status", 190, false), ("Age", 60, true), ("Poster", 130, false), ("Group", 130, false), ("Dl. folder", 260, false));
    private readonly FastList _unpack = new(("Name", 480, false), ("Step", 110, false), ("Progress", 120, false), ("Finished", 125, false), ("Size", 90, true), ("Details", 260, false), ("Dl. folder", 380, false));
    private readonly FastList _servers = new(("Active", 55, false), ("Server", 170, false), ("Port", 55, true), ("Encrypted", 75, false), ("Connections", 85, true), ("Role", 190, false), ("Header search", 95, false), ("Status", 250, false), ("Speed", 85, true), ("Received", 95, true));
    private readonly List<ToolButton> _needServer = [];
    private bool _switching;
    private readonly FastList _searches = new(("NZB link", 430, false), ("Step", 130, false), ("Progress", 130, false), ("Details", 460, false), ("Result of each source", 600, false), ("Started", 70, false));
    private readonly List<SearchJob> _searchJobs = [];
    private readonly List<ToolButton> _needSearch = [];
    private readonly SpeedMeter _searchMeter = new();
    private readonly FastList _connections = new(("#", 32, true), ("Server", 170, false), ("Bot action", 250, false), ("Progress", 80, false), ("Description", 460, false), ("Speed", 80, true));
    private readonly SpeedGraph _graph = new() { Dock = DockStyle.Left, Width = 200 };
    private readonly TrackBar _limit = new() { Dock = DockStyle.Left, Orientation = Orientation.Vertical, Minimum = 5, Maximum = 100, TickStyle = TickStyle.None, Width = 28, AutoSize = false };
    private readonly TextBox _filter = new() { PlaceholderText = "Search download queue", Width = 240 };
    private readonly ToolTip _tips = new();
    private readonly Panel _content = new() { Dock = DockStyle.Fill }, _bottom = new() { Dock = DockStyle.Bottom };
    private readonly TabStrip _tabs = new();
    private readonly Panel _toolbars = new() { Dock = DockStyle.Top, Height = 72, BackColor = Color.FromArgb(240, 240, 240) };
    private readonly List<(Control Page, Control? Toolbar)> _pages = [];
    private readonly List<ToolButton> _needSelection = [];
    private static readonly Color Blue = Color.FromArgb(0, 120, 212), Orange = Color.FromArgb(230, 145, 20), Green = Color.FromArgb(70, 150, 40), Dark = Color.FromArgb(80, 80, 80);
    private readonly ToolStripStatusLabel _speed = new("Speed : 0.0 MB/s") { AutoSize = false, Width = 150, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _space = new("Space : ") { AutoSize = false, Width = 140, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _state = new("") { Spring = true, TextAlign = ContentAlignment.MiddleCenter };
    private ToolButton _online = null!;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly CancellationTokenSource _stop = new();

    private readonly HashSet<long> _open = [];
    private List<(NzbJob Job, NzbFile? File)> _rows = [];
    private List<(NzbJob? Job, HistoryItem? Old)> _unpackRows = []; // Job is null for downloads finished before the start
    private readonly Queue<(long Time, long Bytes)> _samples = new();
    private double _rate;
    private DateTime? _resumeAt;
    private int _ticks, _whenDone;
    private bool _wasBusy, _lowSpace, _closing;

    public MainForm(string pipeName, string[] nzbs)
    {
        Text = Title; Font = new Font("Segoe UI", 9f); ClientSize = new Size(1500, 900); MinimumSize = new Size(800, 420);
        StartPosition = FormStartPosition.CenterScreen; AllowDrop = true; KeyPreview = true;
        FastList.TableView = _settings.TableView;
        using (var icon = typeof(MainForm).Assembly.GetManifestResourceStream("nzbleecher.ico")!) Icon = new Icon(icon); // all sizes, for title bar and taskbar
        RestoreWindow();
        BuildTray();

        var pauseMenu = new ContextMenuStrip();
        foreach (int m in new[] { 10, 30, 60, 120, 300 }) pauseMenu.Items.Add($"Pause for {m} minutes", null, (_, _) => { _engine.Paused = true; _resumeAt = DateTime.Now.AddMinutes(m); });
        _online = Tool("Online", '\uE774', Blue, "Click: pause or resume everything. Right click: pause for a while.", () => { _engine.Paused = !_engine.Paused; _resumeAt = null; _lowSpace = false; Log(_engine.Paused ? "Downloads paused" : "Downloads resumed"); }, true);
        _online.ContextMenuStrip = pauseMenu;
        BuildServerTab(); BuildQueueTab(); BuildUnpackTab(); BuildSearchTab(); BuildBrowseTab(); BuildWatchTab();
        BuildLogTab();
        _tabs.Changed += i =>
        {
            for (int p = 0; p < _pages.Count; p++) { _pages[p].Page.Visible = p == i; if (_pages[p].Toolbar is { } t) t.Visible = p == i; }
        };
        var right = Bar(Tool("Folder", '\uE8B7', Orange, "Open the download folder", OpenDownloads, true), Tool("Settings", '\uE713', Blue, "General settings", EditSettings, true));
        right.Dock = DockStyle.Right; right.AutoSize = true;
        var left = Bar(_online);
        left.Dock = DockStyle.Left; left.AutoSize = true;
        _toolbars.Controls.AddRange([right, left]);
        foreach (var (_, toolbar) in _pages) toolbar?.BringToFront();

        _connections.GetCell = (r, c) =>
        {
            if (r >= _engine.Connections.Length) return new Cell("");
            var x = _engine.Connections[r];
            Color? color = x.Error ? Color.Firebrick : x.Busy ? null : Color.Gray;
            return c switch
            {
                0 => new Cell($"{x.Number}", Color: color), 1 => new Cell(x.Server, Color: color), 2 => new Cell(x.Action, Color: color),
                3 => x.Busy ? new Cell("", x.Progress) : new Cell(""), 4 => new Cell(x.Description), _ => new Cell(x.Busy ? $"{x.Speed / 1024:N0} KB/s" : ""),
            };
        };
        _limit.Value = Math.Clamp(_settings.LimitPercent, 5, 100);
        _limit.ValueChanged += (_, _) => { _settings.LimitPercent = _limit.Value; ApplyLimit(); };
        _graph.Width = Math.Clamp(_settings.GraphWidth, 60, 3000);
        _bottom.Controls.AddRange([_connections, new Splitter { Dock = DockStyle.Left, Width = 4, MinSize = 60, MinExtra = 200, BackColor = Color.FromArgb(200, 215, 232) }, _graph, _limit]);
        _connections.BringToFront();
        _bottom.Height = Math.Clamp(_settings.BottomHeight, 97, 700);
        var splitter = new Splitter { Dock = DockStyle.Bottom, Height = 4, BackColor = Color.FromArgb(200, 215, 232) };

        var status = new StatusStrip { AutoSize = false, Height = 28, ShowItemToolTips = true };
        status.Items.AddRange([_speed, _space, _state, new ToolStripStatusLabel("v" + Application.ProductVersion.Split('+')[0])]);
        Controls.AddRange([_content, splitter, _bottom, status, _toolbars, _tabs]);
        _content.BringToFront();

        DragEnter += (_, e) => e.Effect = e.Data!.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => Import((string[])e.Data!.GetData(DataFormats.FileDrop)!);
        KeyDown += OnKey;
        _timer.Tick += (_, _) => Tick();
        FormClosing += OnClosingAsync;
        Shown += async (_, _) =>
        {
            if (_settings.Servers.Count == 0) await EditServerAsync(null);
            Open(nzbs);
        };
        StartSession();
        _engine.Paused = _settings.StartPaused;
        _ = ListenAsync(pipeName);
        _timer.Start();
        _tabs.Activate(_settings.Servers.Count == 0 ? 0 : 1);
        Tick();
    }

    // ---- session -------------------------------------------------------------------------------------------------

    private void StartSession()
    {
        _store = new QueueStore(Path.Combine(AppSettings.Folder, "queue.db"));
        LoadHistory();
        _engine = new DownloadEngine(_settings.ToServers(), _store);
        _engine.Log += Log;
        _post = new PostProcessor(_engine, () => _settings.PasswordList().Select(p => p.Value), () => new PostOptions(_settings.Unpack, _settings.DeleteArchives, _settings.DeletePar2, _settings.CheckPasswordEarly));
        _post.Changed += j => { if (j.Stage >= JobStage.Done && j.Percent == 0) Log($"{j.Name}: {Step(j)} {j.Message}"); };
        _post.Changed += j => { if (j.Stage == JobStage.Done) Remember(j); };
        _post.Changed += j => { if (j.Stage == JobStage.Done && _settings.DeleteNzb && j.NzbPath.Length > 0) RecycleNzb(j.NzbPath); };
        _post.PasswordWorked += (j, password) => { _settings.Remember(password, j.Name); };
        foreach (var j in _engine.Jobs) if (_settings.PasswordList().TrueForAll(p => p.Value != j.Password)) _settings.Remember(j.Password, j.Name);
        if (_settings.ForgetOld() is > 0 and var old) Log($"{old} old archive passwords deleted");
        ApplyLimit();
        _engine.Start();
        _post.Start();
    }

    private async Task StopSessionAsync()
    {
        await _post.DisposeAsync();
        await _engine.DisposeAsync();
        _store.Dispose();
    }

    private void EditSettings()
    {
        using var d = new SettingsDialog(_settings, EditPasswords);
        if (d.ShowDialog(this) != DialogResult.OK) return;
        ApplyLimit();
        FastList.TableView = _settings.TableView;
        Invalidate(true);
    }

    /// <summary>Saves the server list and reconnects if the active servers changed. The queue continues where it was.</summary>
    private async Task ApplyServersAsync(List<ServerSettings> before)
    {
        _settings.Save();
        if (_settings.ToServers().SequenceEqual(before)) return;
        bool paused = _engine.Paused;
        _switching = true;
        _timer.Stop();
        Enabled = false;
        try
        {
            await Task.Run(StopSessionAsync);
            StartSession();
            _engine.Paused = paused;
        }
        finally { Enabled = true; _switching = false; _timer.Start(); }
        Tick();
    }

    // ---- NZB search ----------------------------------------------------------------------------------------------

    private void BuildSearchTab()
    {
        ToolButton OnSearch(string text, char symbol, Color color, string tip, Action<SearchJob> action, bool tall = false)
        {
            var b = Tool(text, symbol, color, tip, () => { foreach (var j in SelectedSearches()) action(j); }, tall);
            _needSearch.Add(b);
            return b;
        }
        AddTab("Search", SearchPage(), Bar([.. SearchTools(),
            Tool("Paste link", '\uE77F', Green, "Search for the NZB link in the clipboard (Ctrl+V)", PasteLink, true),
            Tool("By header", '\uE8EC', Dark, "Enter a header, group and date by hand", () => { using var d = new SearchDialog(); if (d.ShowDialog(this) == DialogResult.OK && d.Request is { } r) StartSearch(r); }, true),
            Pair(OnSearch("Again", '\uE72C', Blue, "Repeat the selected searches", j => { if (!j.Running) _ = RunSearchAsync(j); }),
                 OnSearch("Cancel", '\uE711', Dark, "Cancel the selected searches", j => j.Cancel())),
            Pair(Tool("Clear", '\uEA99', Orange, "Remove finished searches from the list", () => _searchJobs.RemoveAll(j => !j.Running)),
                 OnSearch("Delete", '\uE74D', Color.Firebrick, "Remove the selected searches", j => { j.Cancel(); _searchJobs.Remove(j); }))]));
        _searches.GetCell = (r, c) =>
        {
            if (r >= _searchJobs.Count) return new Cell("");
            var j = _searchJobs[r];
            return c switch
            {
                0 => new Cell(j.Request.Title), 2 => new Cell($"{j.Part * 100:0} %", j.Part), 3 => new Cell(j.Detail), 4 => new Cell(j.Notes), 5 => new Cell($"{j.Started:HH:mm}"),
                _ => j.Stage switch
                {
                    SearchStage.Waiting => new Cell("Waiting"), SearchStage.Sites => new Cell("Asking the sites"), SearchStage.Headers => new Cell("Reading headers"),
                    SearchStage.Found => new Cell("Found", Color: Color.SeaGreen), SearchStage.NotFound => new Cell("Not found", Color: Color.Firebrick), _ => new Cell("Cancelled", Color: Color.Gray),
                },
            };
        };
    }

    private List<SearchJob> SelectedSearches() => _searches.SelectedIndices.Cast<int>().Where(i => i < _searchJobs.Count).Select(i => _searchJobs[i]).ToList();

    /// <summary>NZB files and links from the command line, another start of the program or the clipboard.</summary>
    private void Open(IReadOnlyCollection<string> items)
    {
        Import(items.Where(i => !SearchRequest.IsLink(i)));
        foreach (string link in items.Where(SearchRequest.IsLink))
            try { StartSearch(SearchRequest.Parse(link)); }
            catch (FormatException e) { Log("NZB link: " + e.Message); }
    }

    private void PasteLink()
    {
        string text = "";
        try { text = Clipboard.GetText(); } catch (System.Runtime.InteropServices.ExternalException) { }
        var links = text.Split('\n', StringSplitOptions.TrimEntries).Where(SearchRequest.IsLink).ToList();
        if (links.Count == 0) MessageBox.Show(this, "There is no NZB link in the clipboard.", Text); else Open(links);
    }

    private void StartSearch(SearchRequest request)
    {
        var job = new SearchJob(request);
        _searchJobs.Insert(0, job);
        _settings.Remember(request.Password, request.Title);
        _tabs.Activate(3);
        _ = RunSearchAsync(job);
    }

    private async Task RunSearchAsync(SearchJob job)
    {
        var post = await job.RunAsync(_settings, host => _engine.Connections.Count(c => c.Busy && c.Server == host), _searchMeter, _stop.Token);
        if (_closing) return;
        if (post is null) { Log($"Search {job.Request.Title}: {(job.Stage == SearchStage.Cancelled ? "cancelled" : "not found")}. {job.Notes}"); return; }
        while (_switching) await Task.Delay(200);
        try
        {
            var nzb = NzbParser.Parse(post.ToXml(), job.Request.Title);
            if (job.Request.Password.Length > 0) nzb.Password = job.Request.Password;
            bool added = AddJobs([nzb]) > 0;
            Log($"Search {job.Request.Title}: found on {post.Source}, {(added ? "download added" : "already downloaded")}");
        }
        catch (Exception e) { Log($"Search {job.Request.Title}: {e.Message}"); }
        Tick();
    }

    // ---- servers -------------------------------------------------------------------------------------------------

    private void BuildServerTab()
    {
        ToolButton OnServer(string text, char symbol, Color color, string tip, Action<ServerEntry> action, bool tall = false)
        {
            var b = Tool(text, symbol, color, tip, () => { if (SelectedServer() is { } s) action(s); }, tall);
            _needServer.Add(b);
            return b;
        }
        AddTab("Manager", ManagerPage(), Bar([
            Tool("Add", '\uE710', Green, "Add a news server", () => _ = EditServerAsync(null), true),
            OnServer("Edit", '\uE70F', Blue, "Change the selected server (double click)", s => _ = EditServerAsync(s), true),
            OnServer("On / Off", '\uE7E8', Orange, "Switch the selected server on or off", s => _ = ChangeServersAsync(() => s.Enabled = !s.Enabled), true),
            Pair(OnServer("Up", '\uE74A', Blue, "Higher priority", s => _ = MoveServerAsync(s, -1)), OnServer("Down", '\uE74B', Blue, "Lower priority", s => _ = MoveServerAsync(s, 1))),
            OnServer("Test", '\uE73E', Green, "Connect and log in once", s => _ = TestServerAsync(s), true),
            Pair(OnServer("Reset", '\uE72C', Dark, "Set the traffic counter to zero", s => { s.BytesReceived = 0; _settings.Save(); }),
                 OnServer("Delete", '\uE74D', Color.Firebrick, "Delete the selected server", s =>
                 {
                     if (MessageBox.Show(this, $"Delete {s.Host}?", Text, MessageBoxButtons.OKCancel) == DialogResult.OK) _ = ChangeServersAsync(() => _settings.Servers.Remove(s));
                 })), .. GroupTools()]));
        _servers.MultiSelect = false;
        _servers.GetCell = ServerCell;
        _servers.MouseDoubleClick += (_, e) => { if (SelectedServer() is { } s && e.X >= _servers.Columns[0].Width) _ = EditServerAsync(s); };
        _servers.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left && e.X < _servers.Columns[0].Width && SelectedServer() is { } s) _ = ChangeServersAsync(() => s.Enabled = !s.Enabled); };
    }

    private ServerEntry? SelectedServer() => _servers.SelectedIndices.Count > 0 && _servers.SelectedIndices[0] < _settings.Servers.Count ? _settings.Servers[_servers.SelectedIndices[0]] : null;

    private async Task ChangeServersAsync(Action change)
    {
        if (_switching) return;
        CountTraffic();
        var before = _settings.ToServers();
        change();
        await ApplyServersAsync(before);
    }

    private async Task EditServerAsync(ServerEntry? entry)
    {
        if (_switching) return;
        CountTraffic();
        var before = _settings.ToServers();
        var s = entry ?? new ServerEntry();
        using var d = new ServerDialog(s, entry is null, s.HeaderSearch ?? (entry is null ? _settings.Servers.Count == 0 : _settings.SearchServers.Contains(s)));
        if (d.ShowDialog(this) != DialogResult.OK) return;
        if (entry is null) _settings.Servers.Add(s);
        await ApplyServersAsync(before);
    }

    private Task MoveServerAsync(ServerEntry s, int by)
    {
        int from = _settings.Servers.IndexOf(s), to = from + by;
        if (to < 0 || to >= _settings.Servers.Count) return Task.CompletedTask;
        _servers.SelectedIndices.Clear();
        _servers.SelectedIndices.Add(to);
        return ChangeServersAsync(() => { _settings.Servers.RemoveAt(from); _settings.Servers.Insert(to, s); });
    }

    private async Task TestServerAsync(ServerEntry s)
    {
        s.TestResult = "Testing ...";
        try
        {
            var w = Stopwatch.StartNew();
            using var c = new NntpConnection(s.ToSettings(), new SpeedMeter());
            await c.ConnectAsync(_stop.Token);
            s.TestResult = $"Test OK, connected in {w.ElapsedMilliseconds} ms";
        }
        catch (Exception e) { s.TestResult = "Test failed: " + e.Message; }
        string shown = s.TestResult;
        try { await Task.Delay(15_000, _stop.Token); } catch (OperationCanceledException) { }
        if (s.TestResult == shown) s.TestResult = ""; // back to the live status
    }

    /// <summary>Adds the bytes of the current session to the counters of the servers.</summary>
    private void CountTraffic()
    {
        var active = _settings.ActiveServers;
        foreach (var c in _engine.Connections) if (c.Level < active.Count) active[c.Level].BytesReceived += c.TakeBytes();
    }

    private Cell ServerCell(int row, int column)
    {
        if (row >= _settings.Servers.Count) return new Cell("");
        var s = _settings.Servers[row];
        int level = s.Enabled ? _settings.ActiveServers.IndexOf(s) : -1;
        var links = level < 0 ? [] : _engine.Connections.Where(c => c.Level == level).ToList();
        int busy = links.Count(c => c.Busy);
        string? error = links.FirstOrDefault(c => c.Error)?.Action;
        Color? color = s.Enabled ? null : Color.Gray;
        return column switch
        {
            0 => new Cell(s.Enabled ? "  \u2611" : "  \u2610", Color: color), 1 => new Cell(s.Host, Color: color), 2 => new Cell($"{s.Port}", Color: color),
            3 => new Cell(s.UseTls ? "Yes" : "No", Color: s.UseTls ? color : Color.Firebrick), 4 => new Cell($"{s.Connections}", Color: color),
            5 => new Cell(level < 0 ? "Off" : level == 0 ? "Main server" : "Backup, connect on demand", Color: color),
            6 => new Cell(_settings.SearchServers.Contains(s) ? $"Yes, {s.SearchConnections}" : "No", Color: color),
            7 => s.TestResult.Length > 0 ? new Cell(s.TestResult, Color: s.TestResult.StartsWith("Test failed") ? Color.Firebrick : Color.SeaGreen)
                : error is not null ? new Cell(error, Color: Color.Firebrick)
                : new Cell(level < 0 ? "" : busy > 0 ? $"Downloading, {busy} of {s.Connections} connections" : "Waiting", Color: color),
            8 => new Cell(busy > 0 ? $"{links.Sum(c => c.Speed) / 1024:N0} KB/s" : ""),
            _ => new Cell(Format.Size(s.BytesReceived), Color: color),
        };
    }

    private void ApplyLimit()
    {
        _engine.Meter.Limit = _limit.Value >= 100 ? 0 : (long)(_settings.LineMbit * 125_000L * (_limit.Value / 100.0));
        _tips.SetToolTip(_limit, _limit.Value >= 100 ? "No speed limit" : $"Limit: {Format.Speed(_engine.Meter.Limit)}");
    }

    private async void OnClosingAsync(object? sender, FormClosingEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        if (_settings.CloseToTray && !_exit && e.CloseReason == CloseReason.UserClosing) { HideToTray(); return; }
        KeepLayout();
        _closing = true;
        _timer.Stop();
        Enabled = false;
        _stop.Cancel();
        await Task.Run(StopSessionAsync);
        try { await Task.WhenAll(_groupTasks); } catch (Exception) { }
        _groupList.Dispose();
        CountTraffic();
        AddLog("Closed");
        _matchStore.Dispose();
        _tray.Dispose();
        _settings.Save();
        Close();
    }

    private async Task ListenAsync(string name)
    {
        while (!_stop.IsCancellationRequested)
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token);
                using var r = new StreamReader(pipe);
                var files = (await r.ReadToEndAsync(_stop.Token)).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                ShowWindow();
                Open(files);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
    }

    private bool Import(IEnumerable<string> paths, string? keptAs = null)
    {
        bool all = true;
        var jobs = new List<NzbJob>();
        foreach (string p in paths.Where(p => p.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase)))
            try
            {
                var job = NzbParser.ParseFile(p);
                _settings.Remember(job.Password, job.Name);
                job.NzbPath = keptAs ?? Path.GetFullPath(p);
                if (keptAs is null) { jobs.Add(job); continue; }
                if (Known.Find(job) is { } old) Log($"{job.Name}: was downloaded before as {old.Name}"); // the import folder never asks
                AddJob(job);
                Log("Imported " + job.Name);
            }
            catch (Exception e) { all = false; Log($"Import failed, {Path.GetFileName(p)}: {e.Message}"); }
        if (jobs.Count > 0 && AddJobs(jobs) is > 0 and var n) Log(jobs.Count == 1 ? "Imported " + jobs[0].Name : $"Imported {n} NZB files");
        Tick();
        return all;
    }

    private void AddJob(NzbJob job)
    {
        _engine.Add(job, _settings.GroupSubfolder && job.Group.Length > 0 ? Path.Combine(_settings.DownloadFolder, NzbParser.SafeName(job.Group, "other")) : _settings.DownloadFolder);
        KnownChanged();
    }

    private void RecycleNzb(string path)
    {
        try
        {
            if (File.Exists(path)) Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException) { Log("NZB not deleted: " + e.Message); }
    }

    private void ScanWatchFolder()
    {
        if (_settings.WatchFolder.Length == 0 || !Directory.Exists(_settings.WatchFolder)) return;
        foreach (string p in Directory.GetFiles(_settings.WatchFolder, "*.nzb"))
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(p) < TimeSpan.FromSeconds(2)) continue; // may still be written
            bool ok = Import([p], p + ".imported");
            try { File.Move(p, p + (ok ? ".imported" : ".failed"), true); }
            catch (IOException e) { Log("Watch folder off, cannot rename: " + e.Message); _settings.WatchFolder = ""; }
        }
    }

    private void Log(string text)
    {
        if (IsDisposed || !IsHandleCreated) { if (!IsDisposed) AddLog(text); return; }
        BeginInvoke(() => AddLog(text));
    }

    // ---- tabs ----------------------------------------------------------------------------------------------------

    private void AddTab(string title, Control list, Control? toolbar)
    {
        var page = new Panel { Dock = DockStyle.Fill, Visible = false };
        page.Controls.Add(list);
        _content.Controls.Add(page);
        if (toolbar is not null) { toolbar.Visible = false; _toolbars.Controls.Add(toolbar); }
        _tabs.Titles.Add(title);
        _pages.Add((page, toolbar));
    }

    private ToolButton Tool(string text, char symbol, Color color, string tip, Action click, bool tall = false, bool needsSelection = false)
    {
        var b = new ToolButton(text, symbol, color, tall);
        b.Click += (_, _) => { click(); Tick(); };
        _tips.SetToolTip(b, tip);
        if (needsSelection) _needSelection.Add(b);
        return b;
    }

    private void OpenDownloads()
    {
        Directory.CreateDirectory(_settings.DownloadFolder);
        Process.Start(new ProcessStartInfo(_settings.DownloadFolder) { UseShellExecute = true });
    }

    private static FlowLayoutPanel Pair(params Control[] c)
    {
        var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Size = new Size(c.Max(x => x.Width) + 4, 70), Margin = new Padding(1), WrapContents = false };
        p.Controls.AddRange(c);
        return p;
    }

    private static FlowLayoutPanel Bar(params Control[] c)
    {
        var p = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        p.Controls.AddRange(c);
        return p;
    }

    private void BuildQueueTab()
    {
        var after = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
        after.Items.AddRange(["After: do nothing", "After: close program", "After: shut down PC"]);
        after.SelectedIndex = 0;
        after.SelectedIndexChanged += (_, _) => _whenDone = after.SelectedIndex;
        _filter.TextChanged += (_, _) => Tick();
        AddTab("Download", _queue, Bar(
            Pair(Tool("Resume", '\uE768', Green, "Resume the selected downloads", () => Selected().ForEach(j => _engine.SetPaused(j, false)), needsSelection: true),
                 Tool("Pause", '\uE769', Dark, "Pause the selected downloads", () => Selected().ForEach(j => _engine.SetPaused(j, true)), needsSelection: true)),
            Pair(Tool("Up", '\uE74A', Blue, "Alt+Up", () => _engine.Move(Selected(), -1), needsSelection: true),
                 Tool("Down", '\uE74B', Blue, "Alt+Down", () => _engine.Move(Selected(), 1), needsSelection: true)),
            Pair(Tool("Top", '\uE898', Blue, "Alt+Shift+Up", () => _engine.Move(Selected(), int.MinValue), needsSelection: true),
                 Tool("Bottom", '\uE896', Blue, "Alt+Shift+Down", () => _engine.Move(Selected(), int.MaxValue), needsSelection: true)),
            Pair(_filter, after),
            Tool("Delete", '\uE74D', Color.Firebrick, "Remove the selected downloads (Del)", RemoveSelected, true, needsSelection: true),
            Tool("Import NZB", '\uE8E5', Green, "Import NZB files, or drop them on the window", PickNzb, true)));
        _filter.Margin = after.Margin = new Padding(4, 5, 4, 3);
        _queue.RowColor = r => r >= _rows.Count || _rows[r].File is not null ? null : _rows[r].Job switch
        {
            { Stage: JobStage.Failed } => Color.FromArgb(250, 210, 205), { Stage: JobStage.NeedsPassword } => Color.FromArgb(255, 232, 190),
            { Stage: JobStage.Done } => null, { Paused: true } => Color.FromArgb(232, 232, 232), _ => Color.FromArgb(182, 236, 182),
        };
        _queue.GetCell = QueueCell;
        _queue.RowDoubleClick += () => { foreach (var j in Selected()) if (!_open.Remove(j.Id)) _open.Add(j.Id); Tick(); };
        _queue.ContextMenuStrip = JobMenu(Selected, () => Selected().Select(j => j.Folder));
    }

    private void BuildUnpackTab()
    {
        AddTab("Unpacker", _unpack, Bar(
            Tool("Retry", '\uE72C', Blue, "Check and unpack the selected downloads again", () => SelectedUnpack().ForEach(j => _post.Retry(j)), true),
            Tool("Passwords", '\uE8D7', Orange, "All archive passwords (Alt+M)", EditPasswords, true),
            Pair(Tool("Clear", '\uEA99', Orange, "Empty this list and delete the whole history", ClearHistory),
                 Tool("Delete", '\uE74D', Color.Firebrick, "Remove the selected entries, the files stay (Del)", RemoveUnpacked))));
        _unpack.GetCell = UnpackCell;
        _unpack.RowDoubleClick += () => AskPassword(SelectedUnpack().Where(j => j.Stage == JobStage.NeedsPassword).ToList());
        _unpack.ContextMenuStrip = JobMenu(SelectedUnpack, () => SelectedUnpackRows().Select(r => r.Job?.Folder ?? r.Old!.Folder));
    }

    private ContextMenuStrip JobMenu(Func<List<NzbJob>> jobs, Func<IEnumerable<string>> folders)
    {
        var m = new ContextMenuStrip();
        m.Items.Add("Open folder", null, (_, _) => { foreach (string f in folders().Where(Directory.Exists).Take(3)) Process.Start(new ProcessStartInfo(f) { UseShellExecute = true }); });
        m.Items.Add("Enter password ...", null, (_, _) => AskPassword(jobs()));
        m.Items.Add("Retry", null, (_, _) => jobs().ForEach(j => _post.Retry(j)));
        return m;
    }

    // ---- actions -------------------------------------------------------------------------------------------------

    private List<NzbJob> Selected() => _queue.SelectedIndices.Cast<int>().Where(i => i < _rows.Count).Select(i => _rows[i].Job).Distinct().ToList();
    private List<(NzbJob? Job, HistoryItem? Old)> SelectedUnpackRows() => _unpack.SelectedIndices.Cast<int>().Where(i => i < _unpackRows.Count).Select(i => _unpackRows[i]).ToList();
    private List<NzbJob> SelectedUnpack() => SelectedUnpackRows().Select(r => r.Job).OfType<NzbJob>().ToList();

    private void RemoveSelected() => RemoveJobs(Selected(), []);
    private void RemoveUnpacked() => RemoveJobs(SelectedUnpack(), SelectedUnpackRows().Select(r => r.Old).OfType<HistoryItem>().ToList());

    private void RemoveJobs(List<NzbJob> jobs, List<HistoryItem> old)
    {
        int busy = jobs.Count(j => j.Stage != JobStage.Done);
        if (busy > 0 && _settings.ConfirmRemove && MessageBox.Show(this, $"Remove {busy} unfinished download(s) from the queue?", Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        Forget(old);
        jobs.ForEach(_engine.Remove);
        KnownChanged();
        _queue.SelectedIndices.Clear();
        _unpack.SelectedIndices.Clear();
    }

    private void PickNzb()
    {
        using var d = new OpenFileDialog { Filter = "NZB files|*.nzb", Multiselect = true };
        if (d.ShowDialog(this) == DialogResult.OK) Import(d.FileNames);
    }

    private void EditPasswords()
    {
        using var d = new PasswordDialog(_settings);
        d.ShowDialog(this);
        if (d.Added) foreach (var j in _engine.Jobs.Where(j => j.Stage == JobStage.NeedsPassword)) _post.Retry(j);
    }

    private void AskPassword(List<NzbJob> jobs)
    {
        foreach (var j in jobs)
        {
            using var d = new AskDialog("Password", j.Name, j.Password ?? "");
            if (d.ShowDialog(this) != DialogResult.OK) return;
            _settings.Remember(d.Value, j.Name);
            _settings.Save();
            j.Password = d.Value;
            if (j.Stage is JobStage.NeedsPassword or JobStage.Failed) _post.Retry(j, d.Value);
        }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        Action? a = e.KeyData switch
        {
            Keys.Alt | Keys.M => EditPasswords,
            Keys.Alt | Keys.Up when _tabs.Active == 1 => () => _engine.Move(Selected(), -1),
            Keys.Alt | Keys.Down when _tabs.Active == 1 => () => _engine.Move(Selected(), 1),
            Keys.Alt | Keys.Shift | Keys.Up => () => _engine.Move(Selected(), int.MinValue),
            Keys.Alt | Keys.Shift | Keys.Down => () => _engine.Move(Selected(), int.MaxValue),
            Keys.Control | Keys.Alt | Keys.H => () => _bottom.Visible = !_bottom.Visible,
            Keys.Control | Keys.V when _tabs.Active == SearchTab && !_words.Focused && !_posterBox.Focused && !_groupBox.Focused => PasteLink,
            Keys.F5 when _tabs.Active == BrowseTab => () => Fetch(SelectedViews(), FetchKind.New, 0),
            Keys.Delete when _queue.Focused => RemoveSelected,
            Keys.Delete when _unpack.Focused => RemoveUnpacked,
            _ => null,
        };
        if (a is null) return;
        e.Handled = e.SuppressKeyPress = true;
        a();
        Tick();
    }

    // ---- display -------------------------------------------------------------------------------------------------

    private static string Step(NzbJob j) => j.Stage switch
    {
        JobStage.Downloading => j.Paused ? "Paused" : "Downloading", JobStage.Checking => "Checking", JobStage.Repairing => "Repairing",
        JobStage.Unpacking => "Unpacking", JobStage.Done => "Finished", JobStage.NeedsPassword => "Password needed", _ => "Failed",
    };

    private static Color? StepColor(NzbJob j) => j.Stage switch
    { JobStage.Done => Color.SeaGreen, JobStage.Failed => Color.Firebrick, JobStage.NeedsPassword => Color.DarkOrange, _ => null };

    private Cell QueueCell(int row, int column)
    {
        if (row >= _rows.Count) return new Cell("");
        var (job, file) = _rows[row];
        static string Age(DateTime d) => d.Year < 1980 ? "" : $"{(DateTime.UtcNow - d).TotalDays:0.0}d";
        long size, done, lost;
        if (file is null)
        {
            var active = job.Files.Where(f => !f.Deferred);
            size = active.Sum(f => f.TotalBytes); done = active.Sum(f => f.LoadedBytes); lost = active.Sum(f => f.MissingBytes);
        }
        else { size = file.TotalBytes; done = file.LoadedBytes; lost = file.MissingBytes; }
        double part = size == 0 ? 0 : (double)done / size, bad = size == 0 ? 0 : (double)lost / size;
        var info = file ?? job.Files[0];
        string gone = lost == 0 ? "" : bad < 0.01 ? ", <1% missing" : $", {Math.Floor(bad * 100):0}% missing";
        string counted = lost == 0 ? $"{Format.Kb(done)} ~ {Math.Floor(part * 100):0}%" : $"{Math.Floor(part * 100):0}%{gone}";
        return column switch
        {
            0 when file is null => new Cell($"{(_open.Contains(job.Id) ? "\u25BE" : "\u25B8")} {job.Name}  ( {job.Files.Count(f => !f.IsPar2)} files, {job.Files.Count(f => f.IsPar2)} pars )"),
            0 => new Cell("        " + file!.Name),
            1 => new Cell(Format.Kb(size)),
            2 when file is null => job.Stage switch
            {
                JobStage.Downloading => new Cell(job.Paused ? $"Paused ~ {Math.Floor(part * 100):0}%{gone}" : counted, part, Bad: bad),
                JobStage.Checking or JobStage.Repairing or JobStage.Unpacking => new Cell($"{Step(job)} ~ {job.Percent}%", job.Percent / 100.0),
                JobStage.NeedsPassword when !job.DownloadFinished => new Cell("Paused, password unknown", Color: StepColor(job)),
                JobStage.Failed when job.Message.Length > 0 => new Cell(job.Message, Color: StepColor(job)),
                _ => new Cell(Step(job), Color: StepColor(job)),
            },
            2 => file!.Deferred ? new Cell("Held back for repairs", Color: Color.Gray) : file.MissingCount is > 0 and var m ? new Cell(m == file.Segments.Length ? "Not on the servers" : $"{m} of {file.Segments.Length} parts missing", Color: Color.Firebrick)
                : file.Finished ? new Cell("Complete", Color: Color.SeaGreen) : done > 0 ? new Cell(counted, part) : new Cell("Queued"),
            3 => new Cell(Age(info.Posted)),
            4 => new Cell(info.Poster), 5 => new Cell(info.Group), _ => new Cell(file is null ? job.Folder : ""),
        };
    }

    private Cell UnpackCell(int row, int column)
    {
        if (row >= _unpackRows.Count) return new Cell("");
        var (j, old) = _unpackRows[row];
        double part = j is null || j.Stage == JobStage.Done ? 1 : j.Percent / 100.0;
        return column switch
        {
            0 => new Cell(j?.Name ?? old!.Name), 1 => j is null ? new Cell("Finished", Color: Color.SeaGreen) : new Cell(Step(j), Color: StepColor(j)), 2 => new Cell($"{part * 100:0} %", part),
            3 => new Cell(old is null ? "" : $"{old.Finished.ToLocalTime():dd.MM.yyyy HH:mm}"), 4 => new Cell(Format.Size(old?.Size ?? j!.Files.Sum(f => f.TotalBytes))),
            5 => new Cell(j?.Message ?? ""), _ => new Cell(j?.Folder ?? old!.Folder),
        };
    }

    private void Tick()
    {
        if (_closing || _switching) return;
        var jobs = _engine.Jobs;
        string filter = _filter.Text.Trim();
        var rows = new List<(NzbJob, NzbFile?)>();
        foreach (var j in jobs.Where(j => j.Stage != JobStage.Done)) Show(j);
        _rows = rows;

        var unpack = jobs.Where(j => j.Stage != JobStage.Done && (j.DownloadFinished || j.Stage != JobStage.Downloading)).Select(j => ((NzbJob?)j, (HistoryItem?)null)).ToList();
        var finished = jobs.Where(j => j.Stage == JobStage.Done).ToDictionary(j => j.Id);
        foreach (var h in _history) unpack.Add((finished.Remove(h.Id, out var live) ? live : null, h)); // below the active ones, the newest first
        unpack.AddRange(finished.Values.Select(j => ((NzbJob?)j, (HistoryItem?)null)));
        _unpackRows = unpack;

        void Show(NzbJob j)
        {
            bool match = filter.Length == 0 || j.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);
            var files = match ? j.Files : j.Files.Where(f => f.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
            if (files.Count == 0) return;
            rows.Add((j, null));
            if (_open.Contains(j.Id) || !match) rows.AddRange(files.Select(f => (j, (NzbFile?)f)));
        }
        _queue.SetCount(_rows.Count);
        _unpack.SetCount(_unpackRows.Count);
        _connections.SetCount(_engine.Connections.Length);
        CountTraffic();
        _servers.SetCount(_settings.Servers.Count);
        TickGroups();
        TickServerErrors();
        TickSearch();
        TickWatch();
        TrayText();
        _searches.SetCount(_searchJobs.Count);
        bool search = _searches.SelectedIndices.Count > 0;
        foreach (var b in _needSearch) if (b.Enabled != search) b.Enabled = search;
        int running = _searchJobs.Count(j => j.Running);
        _tabs.SetTitle(3, running > 0 ? $"Search  [ {running} ]" : "Search");
        bool server = SelectedServer() is not null;
        foreach (var b in _needServer) if (b.Enabled != server) b.Enabled = server;
        bool any = _queue.SelectedIndices.Count > 0;
        foreach (var b in _needSelection) if (b.Enabled != any) b.Enabled = any;

        long now = Environment.TickCount64, bytes = _engine.Meter.TotalBytes + _searchMeter.TotalBytes;
        if (_samples.Count > 0 && bytes < _samples.Last().Bytes) _samples.Clear(); // new session
        _samples.Enqueue((now, bytes));
        while (_samples.Count > 7) _samples.Dequeue();
        var first = _samples.Peek();
        _rate = now > first.Time ? (bytes - first.Bytes) * 1000.0 / (now - first.Time) : 0;

        var waiting = jobs.Where(j => !j.DownloadFinished && !j.Paused).SelectMany(j => j.Files).Where(f => !f.Deferred && !f.Finished).ToList();
        long left = waiting.Sum(f => f.TotalBytes - f.DoneBytes);
        _speed.Text = "Speed : " + Format.Speed(_rate);
        _online.Set(_engine.Paused ? "Paused" : "Online", _engine.Paused ? '\uE769' : '\uE774');
        string eta = left > 0 && _rate > 1000 ? Format.Remaining(left / _rate) : "";
        _tabs.SetTitle(1, $"Downloads [ {jobs.Count(j => !j.DownloadFinished)} ] {eta}");
        int waitingUnpack = jobs.Count(j => j.DownloadFinished && j.Stage < JobStage.Done), failed = jobs.Count(j => j.Stage > JobStage.Done);
        _tabs.SetTitle(2, $"Unpacker  [ Q : {waitingUnpack}  F : {failed} ]");
        _state.Text = _resumeAt is { } t ? $"Paused until {t:HH:mm}" : _lowSpace ? "Paused, disk space is low" : _engine.Paused ? "Paused" : _settings.ActiveServers.Count == 0 ? "No active server, see Manager"
            : left > 0 ? $"To leech : {waiting.Count} files, {Format.Size(left)}  [ {eta} ]" + (jobs.Where(j => !j.DownloadFinished && !j.Paused).Sum(j => j.Files.Sum(f => f.MissingCount)) is > 0 and var gone ? $"   {gone:N0} articles are not on the servers" : "") : jobs.Any(j => j.Stage is > JobStage.Downloading and < JobStage.Done) ? "Processing" : "Idle";
        Text = left > 0 ? $"{Format.Speed(_rate)} - {Format.Size(left)} left - {Title}" : Title;
        if (_resumeAt <= DateTime.Now) { _resumeAt = null; _engine.Paused = false; }

        if (_ticks++ % 2 == 0) _graph.Add(_rate);
        if (_ticks % 4 == 0) { CheckSpace(); ScanWatchFolder(); }
        if (_ticks % 240 == 0) { _settings.ForgetOld(); _settings.Save(); } // keeps the traffic counters
        bool busy = waiting.Count > 0 || jobs.Any(j => j.DownloadFinished && j.Stage < JobStage.Done);
        if (_wasBusy && !busy && _whenDone > 0)
        {
            if (_whenDone == 2) Process.Start(new ProcessStartInfo("shutdown", "/s /t 60") { CreateNoWindow = true });
            _exit = true;
            BeginInvoke(Close);
        }
        _wasBusy = busy;
    }

    private void CheckSpace()
    {
        try
        {
            long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_settings.DownloadFolder))!).AvailableFreeSpace;
            _space.Text = "Space : " + Format.Size(free);
            bool low = free < (long)_settings.MinFreeGb << 30;
            if (low && !_lowSpace && !_engine.Paused) { _lowSpace = _engine.Paused = true; Log("Paused, disk space is low"); }
            else if (!low && _lowSpace) { _lowSpace = _engine.Paused = false; }
        }
        catch (Exception e) when (e is IOException or ArgumentException) { _space.Text = "Space : ?"; }
    }
}
