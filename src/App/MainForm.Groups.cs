using System.Diagnostics;
using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>The group list in the Manager and the Browse Groups tab.</summary>
public sealed partial class MainForm
{
    private const int BrowseTab = 4;

    /// <summary>A subscribed group with the state of its update.</summary>
    private sealed class GroupView(string name)
    {
        public readonly string Name = name;
        public long Posts, New;
        public string State = "";
        public double Part;
        public CancellationTokenSource? Stop;
    }

    private readonly FastList _allGroups = new(("Group", 470, false), ("Subscribed", 85, false), ("Articles", 130, true));
    private readonly FastList _myGroups = new(("Group", 225, false), ("New", 60, true), ("Posts", 70, true), ("Status", 150, false));
    private readonly FastList _postList = new(("Subject", 640, false), ("Size", 95, true), ("Files", 75, true), ("Complete", 80, true), ("Age", 65, true), ("Poster", 200, false));
    private readonly TextBox _groupFilter = new() { PlaceholderText = "Search group list", Width = 230 }, _postFilter = new() { PlaceholderText = "Search posts", Width = 260 };
    private readonly CheckBox _onlySubscribed = new() { Text = "Only subscribed", AutoSize = true }, _onlyComplete = new() { Text = "Complete", AutoSize = true }, _onlyNew = new() { Text = "New", AutoSize = true };
    private readonly Label _postCount = new() { AutoSize = true, ForeColor = Color.DimGray };
    private readonly System.Windows.Forms.Timer _filterDelay = new() { Interval = 300 };
    private readonly List<ToolButton> _needAllGroup = [], _needMyGroup = [], _needPost = [];
    private readonly List<Task> _groupTasks = [];
    private readonly Dictionary<long, List<PostFileRow>> _openPosts = [];
    private GroupList _groupList = null!;
    private List<NewsGroup> _groupRows = [];
    private List<GroupView> _views = [];
    private List<PostSet> _posts = [];
    private List<(PostSet Set, PostFileRow? File)> _postRows = [];
    private string _shownGroup = "";
    private readonly Label _shownName = new() { Dock = DockStyle.Top, Height = 24, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(4, 0, 0, 0), BackColor = Color.FromArgb(226, 236, 248), ForeColor = Color.FromArgb(0, 70, 140), UseMnemonic = false, AutoEllipsis = true };
    private int _groupSort = 0, _postSort = 4, _loadNumber;
    private bool _groupDown, _postDown, _fetchingList;

    private static string HeaderFolder => Path.Combine(AppSettings.Folder, "headers");

    // ---- group list (Manager) ------------------------------------------------------------------------------------

    /// <summary>The Manager page: servers left, all groups right.</summary>
    private Control ManagerPage()
    {
        _groupList = new GroupList(Path.Combine(AppSettings.Folder, "groups.db"));
        var page = new Panel { Dock = DockStyle.Fill };
        var left = new Panel { Dock = DockStyle.Left, Width = Math.Clamp(_settings.ManagerWidth, 200, 1400) };
        left.SizeChanged += (_, _) => _settings.ManagerWidth = left.Width;
        left.Controls.Add(_servers);
        _servers.Columns[7].DisplayIndex = 2; // status next to the name
        page.Controls.AddRange([_allGroups, new Splitter { Dock = DockStyle.Left, Width = 4, BackColor = Color.FromArgb(200, 215, 232) }, left]);
        _allGroups.BringToFront();

        _allGroups.GetCell = (r, c) =>
        {
            if (r >= _groupRows.Count) return new Cell("");
            var g = _groupRows[r];
            return c switch { 0 => new Cell(g.Name), 1 => new Cell(g.Subscribed ? "Yes" : "No", Color: g.Subscribed ? Color.SeaGreen : Color.Gray), _ => new Cell($"{g.Articles:N0}") };
        };
        _allGroups.RowColor = r => r < _groupRows.Count && _groupRows[r].Subscribed ? Color.FromArgb(226, 245, 226) : null;
        _allGroups.ColumnClick += (_, e) => { (_groupSort, _groupDown) = (e.Column, e.Column == _groupSort ? !_groupDown : e.Column > 0); ShowAllGroups(); };
        _allGroups.RowDoubleClick += () => { var g = SelectedGroups(); if (g.Count == 1) Subscribe(g, !g[0].Subscribed); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Subscribe", null, (_, _) => Subscribe(SelectedGroups(), true));
        menu.Items.Add("Unsubscribe", null, (_, _) => Subscribe(SelectedGroups(), false));
        menu.Items.Add("Copy name", null, (_, _) => Copy(string.Join(Environment.NewLine, SelectedGroups().Select(g => g.Name))));
        _allGroups.ContextMenuStrip = menu;
        _groupFilter.TextChanged += (_, _) => Delay();
        _onlySubscribed.CheckedChanged += (_, _) => ShowAllGroups();
        _filterDelay.Tick += (_, _) => { _filterDelay.Stop(); if (_tabs.Active == BrowseTab) ShowPosts(); else ShowAllGroups(); };
        ShowAllGroups();
        return page;
    }

    private Control[] GroupTools()
    {
        _groupFilter.Margin = new Padding(4, 6, 4, 6);
        _onlySubscribed.Margin = new Padding(5, 3, 3, 3);
        ToolButton Sub(string text, char symbol, Color color, string tip, bool on)
        {
            var b = Tool(text, symbol, color, tip, () => Subscribe(SelectedGroups(), on));
            b.Width = 112;
            _needAllGroup.Add(b);
            return b;
        }
        var fetch = Tool("Get group list", '\uE896', Orange, "Read the list of all newsgroups from the server", () => _ = FetchGroupListAsync(), true);
        fetch.Width = 96;
        return [fetch, Pair(Sub("Subscribe", '\uE710', Green, "Subscribe the selected groups (double click)", true), Sub("Unsubscribe", '\uE738', Color.Firebrick, "Unsubscribe the selected groups", false)), Pair(_groupFilter, _onlySubscribed)];
    }

    private void Delay() { _filterDelay.Stop(); _filterDelay.Start(); }
    private static void Copy(string text) { if (text.Length > 0) try { Clipboard.SetText(text); } catch (System.Runtime.InteropServices.ExternalException) { } }
    private List<NewsGroup> SelectedGroups() => _allGroups.SelectedIndices.Cast<int>().Where(i => i < _groupRows.Count).Select(i => _groupRows[i]).ToList();

    private void ShowAllGroups()
    {
        // Several words must all occur; "a.b." is short for alt.binaries.
        var words = _groupFilter.Text.Replace("a.b.", "alt.binaries.", StringComparison.OrdinalIgnoreCase).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = _groupList.All.Where(g => (!_onlySubscribed.Checked || g.Subscribed) && Array.TrueForAll(words, w => g.Name.Contains(w, StringComparison.OrdinalIgnoreCase)));
        IOrderedEnumerable<NewsGroup> sorted = _groupSort switch
        { 1 => Order(found, g => g.Subscribed, _groupDown), 2 => Order(found, g => g.Articles, _groupDown), _ => _groupDown ? found.OrderByDescending(g => g.Name, StringComparer.OrdinalIgnoreCase) : found.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase) };
        _groupRows = [.. sorted.ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)];
        _allGroups.SelectedIndices.Clear();
        _allGroups.SetCount(_groupRows.Count);
    }

    private static IOrderedEnumerable<T> Order<T, K>(IEnumerable<T> list, Func<T, K> key, bool down) => down ? list.OrderByDescending(key) : list.OrderBy(key);

    private async Task FetchGroupListAsync()
    {
        if (_fetchingList) return;
        if (_settings.ActiveServers.FirstOrDefault() is not { } server) { MessageBox.Show(this, "There is no active server.", Text); return; }
        _fetchingList = true;
        server.TestResult = "Reading the group list ...";
        try
        {
            var list = await Task.Run(async () =>
            {
                using var c = new NntpConnection(server.ToSettings(), _searchMeter);
                await c.ConnectAsync(_stop.Token);
                var l = await c.ListGroupsAsync(_stop.Token);
                await c.CloseAsync();
                return l;
            });
            _groupList.Replace(list);
            Log($"{server.Host}: {list.Count:N0} newsgroups");
            ShowAllGroups();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log("Group list: " + e.Message); MessageBox.Show(this, "The group list could not be read: " + e.Message, Text); }
        finally { _fetchingList = false; server.TestResult = ""; }
    }

    private void Subscribe(List<NewsGroup> groups, bool on)
    {
        var names = groups.Where(g => g.Subscribed != on).Select(g => g.Name).ToList();
        if (names.Count == 0) return;
        if (!on && !Unload(names)) return;
        _groupList.Subscribe(names, on);
        LoadViews();
        _allGroups.Invalidate();
    }

    /// <summary>Before unsubscribing: stops updates and offers to delete the stored headers. False when the user cancels.</summary>
    private bool Unload(List<string> names)
    {
        var stored = names.Where(n => HeaderStore.Exists(HeaderFolder, n)).ToList();
        if (stored.Count == 0) return true;
        var answer = MessageBox.Show(this, $"Also delete the stored headers of {(stored.Count == 1 ? stored[0] : stored.Count + " groups")}?", Text, MessageBoxButtons.YesNoCancel);
        if (answer == DialogResult.Cancel) return false;
        foreach (var v in _views.Where(v => names.Contains(v.Name))) v.Stop?.Cancel();
        if (answer == DialogResult.Yes) foreach (string n in stored) Track(Task.Run(async () =>
        {
            for (int i = 0; ; i++)
                try { foreach (string end in new[] { "", "-wal", "-shm" }) File.Delete(HeaderStore.PathOf(HeaderFolder, n) + end); return; }
                catch (IOException) when (i < 20) { await Task.Delay(500); } // a stopped update still closes its files
        }));
        return true;
    }

    private void Track(Task t) { _groupTasks.RemoveAll(x => x.IsCompleted); _groupTasks.Add(t); }

    // ---- Browse Groups -------------------------------------------------------------------------------------------

    private void BuildBrowseTab()
    {
        ToolButton G(string text, char symbol, Color color, string tip, Action action, bool tall = false) { var b = Tool(text, symbol, color, tip, action, tall); _needMyGroup.Add(b); return b; }
        ToolButton S(string text, char symbol, Color color, string tip, Action action, bool tall = false) { var b = Tool(text, symbol, color, tip, action, tall); _needPost.Add(b); return b; }
        static ToolButton Wide(ToolButton b) { b.Width = 106; return b; }
        _postFilter.Margin = new Padding(4, 6, 4, 6);
        var checks = new FlowLayoutPanel { Size = new Size(260, 28), Margin = new Padding(3, 0, 0, 0) };
        checks.Controls.AddRange([_onlyNew, _onlyComplete, _postCount]);
        _postCount.Margin = new Padding(3, 5, 0, 0);

        var page = new Panel { Dock = DockStyle.Fill };
        var left = new Panel { Dock = DockStyle.Left, Width = Math.Clamp(_settings.GroupsWidth, 150, 1200) };
        left.SizeChanged += (_, _) => _settings.GroupsWidth = left.Width;
        left.Controls.Add(_myGroups);
        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.AddRange([_postList, _shownName]);
        page.Controls.AddRange([right, new Splitter { Dock = DockStyle.Left, Width = 4, BackColor = Color.FromArgb(200, 215, 232) }, left]);
        right.BringToFront();
        AddTab("Browse Groups", page, Bar(
            G("Update", '\uE72C', Green, "Get new headers of the selected groups (F5)", () => Fetch(SelectedViews(), FetchKind.New, 0), true),
            Pair(Wide(Tool("Update all", '\uE895', Green, "Get new headers of all groups", () => Fetch(_views, FetchKind.New, 0))), G("Stop", '\uE711', Dark, "Stop the selected updates", () => SelectedViews().ForEach(v => v.Stop?.Cancel()))),
            S("Download", '\uE896', Blue, "Download the selected posts (Enter)", DownloadPosts, true),
            Pair(Wide(S("Read", '\uE8BC', Blue, "Show the selected message", () => _ = ReadPostAsync())), Wide(S("Save NZB", '\uE74E', Dark, "Save the selected posts as NZB files", SaveNzb))),
            Pair(_postFilter, checks)));

        _myGroups.GetCell = (r, c) =>
        {
            if (r >= _views.Count) return new Cell("");
            var v = _views[r];
            return c switch
            {
                0 => new Cell(v.Name.StartsWith("alt.binaries.", StringComparison.Ordinal) ? "a.b." + v.Name[13..] : v.Name), 1 => new Cell(v.New > 0 ? $"{v.New:N0}" : "", Color: Color.RoyalBlue), 2 => new Cell(v.Posts > 0 ? $"{v.Posts:N0}" : ""),
                _ => v.Stop is not null && v.Part > 0 ? new Cell(v.State, v.Part) : new Cell(v.State, Color: v.State.StartsWith("Error") ? Color.Firebrick : Color.Gray),
            };
        };
        _myGroups.Current = r => r < _views.Count && _views[r].Name == _shownGroup;
        _myGroups.SelectedIndexChanged += (_, _) => { if (SelectedViews() is [var v] && v.Name != _shownGroup) _ = LoadPostsAsync(v.Name); };
        _myGroups.ContextMenuStrip = GroupMenu();

        _postList.GetCell = PostCell;
        _postList.RowColor = r => r < _postRows.Count && _postRows[r].File is not null ? Color.FromArgb(247, 249, 252) : null;
        _postList.ColumnClick += (_, e) => { (_postSort, _postDown) = (e.Column, e.Column == _postSort ? !_postDown : e.Column is 1 or 2 or 3); ShowPosts(); };
        _postList.RowDoubleClick += () => OpenPost();
        _postList.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = true; if (SelectedPosts() is [var p] && p.Set.Text) OpenPost(); else DownloadPosts(); } };
        _postList.ContextMenuStrip = PostMenu();
        _postFilter.TextChanged += (_, _) => Delay();
        _onlyNew.CheckedChanged += (_, _) => ShowPosts();
        _onlyComplete.CheckedChanged += (_, _) => ShowPosts();
        LoadViews();
    }

    private ContextMenuStrip GroupMenu()
    {
        var m = new ContextMenuStrip();
        void Item(ToolStripItemCollection to, string text, Action action) => to.Add(text, null, (_, _) => { action(); Tick(); });
        Item(m.Items, "Get new headers", () => Fetch(SelectedViews(), FetchKind.New, 0));
        var latest = new ToolStripMenuItem("Get latest headers");
        foreach (long n in new[] { 50_000L, 250_000, 1_000_000, 5_000_000 }) Item(latest.DropDownItems, $"{n:N0}", () => Fetch(SelectedViews(), FetchKind.LastHeaders, n));
        Item(latest.DropDownItems, "Other number ...", () => { if (AskNumber("Get latest headers", "Number of headers", 500_000) is { } n) Fetch(SelectedViews(), FetchKind.LastHeaders, n); });
        m.Items.Add(latest);
        var days = new ToolStripMenuItem("Get headers of the last days");
        foreach (int d in new[] { 1, 3, 7, 14, 30 }) Item(days.DropDownItems, d == 1 ? "1 day" : $"{d} days", () => Fetch(SelectedViews(), FetchKind.Days, d));
        Item(days.DropDownItems, "Other number ...", () => { if (AskNumber("Get headers", "Days", 60) is { } d) Fetch(SelectedViews(), FetchKind.Days, d); });
        m.Items.Add(days);
        Item(m.Items, "Skip to now (catch up)", () => Fetch(SelectedViews(), FetchKind.CatchUp, 0));
        Item(m.Items, "Stop update", () => SelectedViews().ForEach(v => v.Stop?.Cancel()));
        m.Items.Add(new ToolStripSeparator());
        var clean = new ToolStripMenuItem("Delete old headers");
        foreach (int d in new[] { 7, 30, 90, 365 }) Item(clean.DropDownItems, $"Older than {d} days", () => Clean(SelectedViews(), d));
        Item(clean.DropDownItems, "Other number ...", () => { if (AskNumber("Delete old headers", "Older than days", 180) is { } d) Clean(SelectedViews(), (int)Math.Min(d, 36500)); });
        m.Items.Add(clean);
        Item(m.Items, "Delete all headers", () => { if (MessageBox.Show(this, "Delete all stored headers of the selected groups?", Text, MessageBoxButtons.OKCancel) == DialogResult.OK) Clean(SelectedViews(), null); });
        m.Items.Add(new ToolStripSeparator());
        Item(m.Items, "Copy name", () => Copy(string.Join(Environment.NewLine, SelectedViews().Select(v => v.Name))));
        Item(m.Items, "Unsubscribe", () => Subscribe(_groupList.Subscribed.Where(g => SelectedViews().Exists(v => v.Name == g.Name)).ToList(), false));
        m.Opening += (_, e) => e.Cancel = SelectedViews().Count == 0;
        return m;
    }

    private ContextMenuStrip PostMenu()
    {
        var m = new ContextMenuStrip();
        m.Items.Add("Download", null, (_, _) => DownloadPosts());
        m.Items.Add("Read message", null, (_, _) => _ = ReadPostAsync());
        m.Items.Add("Save as NZB ...", null, (_, _) => SaveNzb());
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Show / hide files", null, (_, _) => { foreach (var s in SelectedPosts().Select(p => p.Set).Distinct().ToList()) Toggle(s); ShowPosts(); });
        m.Items.Add("Copy subject", null, (_, _) => Copy(string.Join(Environment.NewLine, SelectedPosts().Select(p => p.File?.Subject ?? p.Set.Name))));
        m.Items.Add("Search this poster on the search engines", null, (_, _) => { if (SelectedPosts() is [var p, ..]) SearchPoster(p.File?.Poster ?? p.Set.Poster); });
        m.Items.Add("Only this poster", null, (_, _) => { if (SelectedPosts() is [var p, ..]) _postFilter.Text = "poster:" + p.Set.Poster; });
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Delete from list", null, (_, _) => DeletePosts());
        m.Opening += (_, e) => e.Cancel = _postList.SelectedIndices.Count == 0;
        return m;
    }

    private long? AskNumber(string title, string label, long value)
    {
        using var d = new AskDialog(title, label, value.ToString());
        return d.ShowDialog(this) == DialogResult.OK && long.TryParse(d.Value.Replace(".", "").Replace(",", "").Trim(), out long n) && n > 0 ? n : null;
    }

    private List<GroupView> SelectedViews() => _myGroups.SelectedIndices.Count == 0 ? _views.FindAll(v => v.Name == _shownGroup) // it is highlighted then
        : _myGroups.SelectedIndices.Cast<int>().Where(i => i < _views.Count).Select(i => _views[i]).ToList();
    private List<(PostSet Set, PostFileRow? File)> SelectedPosts() => _postList.SelectedIndices.Cast<int>().Where(i => i < _postRows.Count).Select(i => _postRows[i]).ToList();

    private void LoadViews()
    {
        var known = _views.ToDictionary(v => v.Name);
        _views = _groupList.Subscribed.Select(g => known.GetValueOrDefault(g.Name) ?? new GroupView(g.Name)).ToList();
        _myGroups.SelectedIndices.Clear();
        _myGroups.SetCount(_views.Count);
        foreach (var v in _views.Where(v => !known.ContainsKey(v.Name))) Track(CountAsync(v));
        if (_shownGroup.Length > 0 && !_views.Exists(v => v.Name == _shownGroup)) { _shownGroup = ""; _posts = []; _openPosts.Clear(); ShowPosts(); }
    }

    private static async Task CountAsync(GroupView v)
    {
        try { (v.Posts, v.New) = await Task.Run(() => { if (!HeaderStore.Exists(HeaderFolder, v.Name)) return (0L, 0L); using var s = new HeaderStore(HeaderFolder, v.Name); return s.Count(); }); }
        catch (Exception e) { v.State = "Error: " + e.Message; }
    }

    private void Fetch(IEnumerable<GroupView> views, FetchKind kind, long amount)
    {
        foreach (var v in views.Where(v => v.Stop is null).ToList()) Track(FetchAsync(v, kind, amount));
    }

    private async Task FetchAsync(GroupView v, FetchKind kind, long amount)
    {
        if (_settings.SearchServers.FirstOrDefault() is not { } server) { v.State = "Error: no server for headers"; return; }
        using var stop = v.Stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        v.Part = 0;
        v.State = "Waiting";
        bool turn = false;
        try
        {
            await SearchJob.HeaderTurn.WaitAsync(stop.Token);
            turn = true;
            v.State = "Connecting";
            Log($"{v.Name}: " + kind switch { FetchKind.LastHeaders => $"getting the latest {amount:N0} headers", FetchKind.Days => $"getting the headers of {amount} days", FetchKind.CatchUp => "skipping to now", _ => "getting new headers" });
            int busy = _engine.Connections.Count(c => c.Busy && c.Server == server.Host);
            var settings = server.ToSettings() with { Connections = Math.Max(Math.Min(4, server.SearchConnections), server.SearchConnections - busy), IdleTimeout = TimeSpan.FromSeconds(30) };
            var clock = Stopwatch.StartNew();
            long n = await Task.Run(async () =>
            {
                using var store = new HeaderStore(HeaderFolder, v.Name) { KeepJunk = !_settings.SkipObfuscated };
                long read = await new GroupUpdate(settings, _searchMeter, store, v.Name)
                {
                    Log = m => BeginInvoke(() => Log($"{v.Name}: {m}")),
                    FirstTime = _settings.FirstHeaders, ConfirmAbove = _settings.AskAboveMillion * 1_000_000L,
                    Progress = (done, total) => { v.Part = (double)done / total; v.State = $"{v.Part:P0} of {total:N0}"; },
                    Confirm = count => Task.FromResult(Invoke(() => MessageBox.Show(this, $"{v.Name}: read {count:N0} headers?\n\nThis can take a while and needs disk space. You can stop at any time and keep what was read.", Text, MessageBoxButtons.OKCancel) == DialogResult.OK)),
                }.RunAsync(kind, amount, stop.Token);
                if (_settings.KeepHeaderDays > 0) store.DeleteOlder(DateTime.UtcNow.AddDays(-_settings.KeepHeaderDays));
                return read;
            });
            v.State = kind == FetchKind.CatchUp ? "Skipped to now" : $"Updated {DateTime.Now:HH:mm}";
            Log($"{v.Name}: {n:N0} headers in {clock.Elapsed.TotalSeconds:0} s");
        }
        catch (OperationCanceledException) { v.State = "Stopped"; if (!_closing) Log($"{v.Name}: stopped, what was read is kept"); }
        catch (Exception e) { v.State = "Error: " + e.Message; Log($"{v.Name}: {e.Message}"); }
        finally { if (turn) SearchJob.HeaderTurn.Release(); v.Stop = null; v.Part = 0; }
        if (_closing) return;
        await CountAsync(v);
        if (_shownGroup == v.Name) await LoadPostsAsync(v.Name);
    }

    private void Clean(List<GroupView> views, int? days)
    {
        foreach (var v in views.Where(v => v.Stop is null && HeaderStore.Exists(HeaderFolder, v.Name))) Track(Work(v));
        async Task Work(GroupView v)
        {
            v.State = "Deleting";
            try
            {
                string done = await Task.Run(() =>
                {
                    using var s = new HeaderStore(HeaderFolder, v.Name);
                    if (days is { } d) return $"{s.DeleteOlder(DateTime.UtcNow.AddDays(-d)):N0} deleted";
                    s.DeleteAll();
                    return "Empty";
                });
                await CountAsync(v);
                v.State = done;
            }
            catch (Exception e) { v.State = "Error: " + e.Message; }
            if (_shownGroup == v.Name) await LoadPostsAsync(v.Name);
        }
    }

    // ---- posts ---------------------------------------------------------------------------------------------------

    private async Task LoadPostsAsync(string group)
    {
        int number = ++_loadNumber;
        if (_shownGroup != group) { _posts = []; _openPosts.Clear(); _shownGroup = group; ShowPosts(); }
        _postCount.Text = "Loading ...";
        try
        {
            var clock = Stopwatch.StartNew();
            var posts = await Task.Run(() => { if (!HeaderStore.Exists(HeaderFolder, group)) return []; using var s = new HeaderStore(HeaderFolder, group); return s.LoadSets(); });
            if (number != _loadNumber || _closing) return; // another group was chosen meanwhile
            long read = clock.ElapsedMilliseconds;
            _posts = posts;
            _openPosts.Clear();
            ShowPosts();
            if (clock.ElapsedMilliseconds > 2000) Log($"{group}: {posts.Count:N0} posts loaded in {read} ms, shown in {clock.ElapsedMilliseconds - read} ms");
        }
        catch (Exception e) { Log($"{group}: {e.Message}"); _postCount.Text = "Error, see Log"; }
    }

    private void ShowPosts()
    {
        string text = _postFilter.Text.Trim(), poster = "";
        if (text.StartsWith("poster:", StringComparison.OrdinalIgnoreCase)) { poster = text[7..].Trim(); text = ""; }
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = _posts.Where(p => (!_onlyNew.Checked || p.New) && (!_onlyComplete.Checked || p.Complete >= 1) && (poster.Length == 0 || p.Poster.Contains(poster, StringComparison.OrdinalIgnoreCase))
            && Array.TrueForAll(words, w => p.Name.Contains(w, StringComparison.OrdinalIgnoreCase)));
        var sorted = _postSort switch
        {
            0 => _postDown ? found.OrderByDescending(p => p.Name, StringComparer.OrdinalIgnoreCase) : found.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            1 => Order(found, p => p.Bytes, _postDown), 2 => Order(found, p => p.Files, _postDown), 3 => Order(found, p => p.Complete, _postDown),
            5 => _postDown ? found.OrderByDescending(p => p.Poster, StringComparer.OrdinalIgnoreCase) : found.OrderBy(p => p.Poster, StringComparer.OrdinalIgnoreCase),
            _ => Order(found, p => p.Date, !_postDown), // youngest first
        };
        var rows = new List<(PostSet, PostFileRow?)>();
        int shown = 0;
        foreach (var p in sorted)
        {
            shown++;
            rows.Add((p, null));
            if (_openPosts.TryGetValue(p.Id, out var files)) rows.AddRange(files.Select(f => (p, (PostFileRow?)f)));
        }
        _shownName.Text = _shownGroup.Length > 0 ? _shownGroup : "No group selected";
        _postList.KeepPlace(r => r < _postRows.Count ? (_postRows[r].Set.Id, _postRows[r].File?.Id ?? 0) : (0, 0), () =>
        {
            _postRows = rows;
            _postList.SelectedIndices.Clear();
            _postList.SetCount(rows.Count);
        });
        _postCount.Text = shown == _posts.Count ? $"{shown:N0} posts" : $"{shown:N0} of {_posts.Count:N0}";
    }

    private Cell PostCell(int row, int column)
    {
        if (row >= _postRows.Count) return new Cell("");
        var (p, f) = _postRows[row];
        static string Age(DateTime d) => (DateTime.UtcNow - d) is var a && a.TotalDays < 1 ? $"{Math.Max(0, a.TotalHours):0.0}h" : $"{a.TotalDays:0.0}d";
        if (f is not null)
        {
            double part = f.Parts == 0 ? 0 : (double)f.Have / f.Parts;
            return column switch
            { 0 => new Cell("        " + f.Subject), 1 => new Cell(Format.Kb(f.Bytes)), 2 => new Cell(f.Text ? "" : $"{f.Have}/{f.Parts}"), 3 => new Cell(f.Text ? "" : $"{Math.Floor(part * 100)} %", Color: part < 1 ? Color.Firebrick : null), 4 => new Cell(Age(f.Date)), _ => new Cell(f.Poster) };
        }
        bool have = !p.Text && Known.Has(p.Name, p.Bytes);
        Color? color = have ? Color.Gray : p.New ? Color.FromArgb(0, 70, 160) : null;
        return column switch
        {
            0 => new Cell($"{(p.Files > 1 ? _openPosts.ContainsKey(p.Id) ? "\u25BE" : "\u25B8" : "   ")} {(have ? "\u2713 " : "")}{p.Name}", Color: color), 1 => new Cell(Format.Kb(p.Bytes)),
            2 => new Cell(p.FilesTotal > 0 ? $"{p.Files}/{Math.Max(p.Files, p.FilesTotal)}" : $"{p.Files}"), 3 => new Cell(p.Text ? "" : $"{Math.Floor(p.Complete * 100)} %", Color: p.Complete < 1 ? Color.Firebrick : Color.SeaGreen),
            4 => new Cell(Age(p.Date)), _ => new Cell(p.Poster),
        };
    }

    private void Toggle(PostSet p)
    {
        if (_openPosts.Remove(p.Id)) return;
        try { using var s = new HeaderStore(HeaderFolder, _shownGroup); _openPosts[p.Id] = s.LoadFiles(p.Id); }
        catch (Exception e) { Log(e.Message); }
    }

    private void OpenPost()
    {
        if (SelectedPosts() is not [var p]) return;
        if (p.File is { Text: true } || (p.File is null && p.Set is { Text: true, Files: 1 })) { _ = ReadPostAsync(); return; }
        if (p.File is not null) return;
        int top = _postList.TopItem?.Index ?? 0;
        Toggle(p.Set);
        ShowPosts();
        if (top < _postRows.Count) _postList.TopItem = _postList.Items[top];
    }

    private async Task ReadPostAsync()
    {
        if (SelectedPosts() is not [var p, ..]) return;
        try
        {
            string group = _shownGroup;
            var file = p.File;
            var servers = _settings.ToServers();
            var content = await Task.Run(async () =>
            {
                List<string> articles;
                using (var s = new HeaderStore(HeaderFolder, group)) articles = s.Articles(file?.Id ?? s.LoadFiles(p.Set.Id)[0].Id);
                foreach (var server in servers.Where(s => s.Host.Length > 0))
                {
                    using var c = new NntpConnection(server, _searchMeter);
                    await c.ConnectAsync(_stop.Token);
                    var found = await ArticleContent.ReadAsync(c, articles, 30 << 20, _stop.Token);
                    await c.CloseAsync();
                    if (found is not null) return found;
                }
                return null;
            });
            if (content is null) { MessageBox.Show(this, "No server has this message.", Text); return; }
            if (content.Message is null) { ShowFile(content, file?.Subject ?? p.Set.Name, file?.Poster ?? p.Set.Poster, file?.Date ?? p.Set.Date); return; }
            var m = MimeKit.MimeMessage.Load(new MemoryStream(content.Message));
            string body = m.TextBody ?? (m.HtmlBody is { } html ? System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", "")) : "(no text)");
            new ReaderForm(m.Subject ?? p.Set.Name, m.From.ToString(), m.Date.ToLocalTime().ToString("f"), Shorten(body)).Show(this);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { MessageBox.Show(this, "The message could not be read: " + e.Message, Text); }
    }

    private static Image? Picture(byte[] data)
    {
        try { return Image.FromStream(new MemoryStream(data)); } // the picture needs its stream open
        catch (ArgumentException) { }
        try
        {   // WebP and others that Windows can read
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
            png.Frames.Add(System.Windows.Media.Imaging.BitmapDecoder.Create(new MemoryStream(data), System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0]);
            var stream = new MemoryStream();
            png.Save(stream);
            return Image.FromStream(stream);
        }
        catch (Exception e) when (e is NotSupportedException or IOException or ArgumentException or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException) { return null; }
    }

    private static string Shorten(string text) => text.Length > 500_000 ? text[..500_000] + "\n..." : text;

    /// <summary>A yEnc file instead of a message: pictures and texts are shown, anything else is only described.</summary>
    private void ShowFile(ArticleContent file, string subject, string poster, DateTime date)
    {
        string when = date.ToLocalTime().ToString("f");
        if (file.AsText() is { } text) { new ReaderForm(subject, poster, when, Shorten(text)).Show(this); return; }
        if (file.Data is not null && Picture(file.Data) is { } picture) { new ReaderForm(subject, poster, when, "", picture).Show(this); return; }
        string name = file.FileName.Length > 0 ? $"{file.FileName}, {Format.Size(file.Size)}" : "damaged or incomplete";
        MessageBox.Show(this, $"This is a file, not a message:\n{name}\n\nUse Download to get it.", Text);
    }

    /// <summary>The selected posts; of a post whose files are selected one by one only those files.</summary>
    private async Task<List<(PostSet Set, FoundPost Post)>> CollectAsync()
    {
        string group = _shownGroup;
        var wanted = SelectedPosts().GroupBy(p => p.Set).Select(g => (Set: g.Key, Files: g.Any(x => x.File is null) ? null : g.Select(x => x.File!.Id).ToHashSet())).ToList();
        return await Task.Run(() => { using var s = new HeaderStore(HeaderFolder, group); return wanted.Select(w => (w.Set, s.Collect(w.Set.Id, group, w.Files))).ToList(); });
    }

    private async void DownloadPosts()
    {
        int count = SelectedPosts().Select(p => p.Set).Distinct().Count();
        if (count == 0 || (count > 20 && MessageBox.Show(this, $"Download {count} posts?", Text, MessageBoxButtons.OKCancel) != DialogResult.OK)) return;
        try
        {
            var again = new List<NzbJob>();
            foreach (var (set, post) in await CollectAsync())
            {
                var job = await Task.Run(() => NzbParser.Parse(post.ToXml(), set.Name));
                while (_switching) await Task.Delay(200);
                if (Known.Find(job) is not null) { again.Add(job); continue; }
                AddJob(job);
                Log($"Added {job.Name}" + (set.Complete < 1 ? $", only {set.Complete:P0} complete" : ""));
            }
            AddJobs(again);
        }
        catch (Exception e) { Log("Download: " + e.Message); MessageBox.Show(this, e.Message, Text); }
        Tick();
    }

    private async void SaveNzb()
    {
        if (SelectedPosts().Count == 0) return;
        using var d = new FolderBrowserDialog { Description = "Folder for the NZB files", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            foreach (var (set, post) in await CollectAsync())
            {
                string name = Path.Combine(d.SelectedPath, NzbParser.SafeName(set.Name, "post")), path = name + ".nzb";
                for (int n = 2; File.Exists(path); n++) path = $"{name} ({n}).nzb";
                await File.WriteAllTextAsync(path, post.ToXml());
            }
        }
        catch (Exception e) { MessageBox.Show(this, e.Message, Text); }
    }

    private async void DeletePosts()
    {
        string group = _shownGroup;
        var ids = SelectedPosts().Select(p => p.Set.Id).ToHashSet();
        try { await Task.Run(() => { using var s = new HeaderStore(HeaderFolder, group); s.DeleteSets(ids); }); }
        catch (Exception e) { Log(e.Message); return; }
        if (group != _shownGroup) return;
        _posts.RemoveAll(p => ids.Contains(p.Id));
        ShowPosts();
        if (_views.Find(v => v.Name == group) is { } view) await CountAsync(view);
    }

    private void TickGroups()
    {
        void Enable(List<ToolButton> buttons, bool on) { foreach (var b in buttons) if (b.Enabled != on) b.Enabled = on; }
        Enable(_needAllGroup, _allGroups.SelectedIndices.Count > 0);
        Enable(_needMyGroup, SelectedViews().Count > 0);
        Enable(_needPost, _postList.SelectedIndices.Count > 0);
        if (_tabs.Active == BrowseTab) _myGroups.Invalidate();
        int busy = _views.Count(v => v.Stop is not null);
        _tabs.SetTitle(BrowseTab, busy > 0 ? $"Browse Groups  [ {busy} ]" : "Browse Groups");
    }
}
