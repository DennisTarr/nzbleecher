using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>Search tab: word search with a result list on top, searches for NZB links below.</summary>
public sealed partial class MainForm
{
    private const int SearchTab = 3;
    private readonly FastList _results = new(("Subject", 660, false), ("Size", 95, true), ("Files", 55, true), ("Complete", 75, false), ("Age", 65, true), ("Group", 200, false), ("Poster", 200, false), ("Engine", 90, false));
    private readonly TextBox _words = new() { PlaceholderText = "Search words, -word to leave out", Width = 290 };
    private readonly TextBox _posterBox = new() { PlaceholderText = "Poster", Width = 170 }, _groupBox = new() { PlaceholderText = "Newsgroup, a.b. works", Width = 170 };
    private readonly NumericUpDown _maxDays = new() { Maximum = 9999, Width = 58 };
    private readonly CheckBox _completeOnly = new() { Text = "Complete", AutoSize = true };
    private readonly Label _resultInfo = new() { Dock = DockStyle.Top, Height = 22, Padding = new Padding(6, 3, 0, 0), ForeColor = Color.DimGray, BackColor = Color.FromArgb(247, 247, 247), Text = "Enter words above and press Enter. NZB links are listed below.", UseMnemonic = false };
    private readonly List<ToolButton> _needResult = [];
    private readonly List<SiteResult> _found = [];
    private List<SiteResult> _resultRows = [];
    private CancellationTokenSource? _wordStop;
    private readonly Dictionary<string, int> _next = [];
    private readonly Dictionary<string, string> _sources = [];
    private ListQuery _lastQuery = new("");
    private string _resultText = "";
    private int _resultSort = 4;
    private bool _resultDown;
    private ToolButton _moreButton = null!;

    private Control SearchPage()
    {
        var page = new Panel { Dock = DockStyle.Fill };
        var links = new Panel { Dock = DockStyle.Bottom, Height = Math.Clamp(_settings.SearchLinksHeight, 60, 600) };
        links.SizeChanged += (_, _) => _settings.SearchLinksHeight = links.Height;
        links.Controls.Add(_searches);
        page.Controls.AddRange([_results, _resultInfo, new Splitter { Dock = DockStyle.Bottom, Height = 4, BackColor = Color.FromArgb(200, 215, 232) }, links]);
        _results.BringToFront();

        _results.GetCell = ResultCell;
        _results.ColumnClick += (_, e) => { (_resultSort, _resultDown) = (e.Column, e.Column == _resultSort ? !_resultDown : e.Column is 1 or 2 or 3); ShowResults(); };
        _results.RowDoubleClick += () => DownloadResults();
        _results.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = true; DownloadResults(); } };
        foreach (var box in new[] { _words, _posterBox, _groupBox }) box.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; _ = SearchWordsAsync(false); } };
        _completeOnly.CheckedChanged += (_, _) => ShowResults();
        _maxDays.Value = Math.Clamp(_settings.SearchMaxDays, 0, 9999);
        _maxDays.ValueChanged += (_, _) => _settings.SearchMaxDays = (int)_maxDays.Value;

        var menu = new ContextMenuStrip();
        menu.Items.Add("Download", null, (_, _) => DownloadResults());
        menu.Items.Add("Save as NZB ...", null, (_, _) => SaveResults());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Search this poster", null, (_, _) => { if (SelectedResults() is [var r, ..]) SearchPoster(r.Poster); });
        menu.Items.Add("Copy subject", null, (_, _) => Copy(string.Join(Environment.NewLine, SelectedResults().Select(r => r.Name))));
        menu.Items.Add("Subscribe to the newsgroup", null, (_, _) => { _groupList.Subscribe(SelectedResults().SelectMany(r => r.Group.Split(", ")).Where(g => g.Length > 0).Distinct(), true); LoadViews(); ShowAllGroups(); });
        menu.Opening += (_, e) => e.Cancel = _results.SelectedIndices.Count == 0;
        _results.ContextMenuStrip = menu;
        return page;
    }

    private Control[] SearchTools()
    {
        static ToolButton Wide(ToolButton b) { b.Width = 118; return b; }
        ToolButton R(string text, char symbol, Color color, string tip, Action action) { var b = Tool(text, symbol, color, tip, action); b.Width = 106; _needResult.Add(b); return b; }
        _words.Margin = new Padding(4, 6, 4, 5);
        _posterBox.Margin = new Padding(4, 6, 4, 5);
        _groupBox.Margin = new Padding(4, 2, 4, 3);
        var line = new FlowLayoutPanel { Size = new Size(298, 30), Margin = new Padding(3, 0, 0, 0), WrapContents = false };
        _maxDays.Margin = new Padding(2, 1, 8, 0);
        _completeOnly.Margin = new Padding(3, 4, 3, 0);
        line.Controls.AddRange([new Label { Text = "Max. days (0 = all)", AutoSize = true, Margin = new Padding(0, 5, 0, 0) }, _maxDays, _completeOnly]);
        _moreButton = Tool("More", '\uE712', Blue, "Load the next 100 results", () => _ = SearchWordsAsync(true), true);
        var tools = new List<Control>
        {
            Pair(_words, line),
            Pair(_posterBox, _groupBox),
            Tool("Search", '\uE721', Blue, "Search all active engines (Enter)", () => _ = SearchWordsAsync(false), true),
            Pair(R("Download", '\uE896', Blue, "Download the selected results (Enter, double click)", DownloadResults), R("Save NZB", '\uE74E', Dark, "Save the selected results as NZB files", SaveResults)),
            _moreButton,
            Pair(Wide(Tool("DynaSearch", '\uE734', Orange, "Repeat this search automatically: list or download new posts", SaveSearch)), Wide(Tool("Engines", '\uE774', Green, "Add, remove and test search engines", () => { using var d = new EnginesDialog(_settings); d.ShowDialog(this); }))),
        };
        return [.. tools];
    }

    private List<SiteResult> SelectedResults() => _results.SelectedIndices.Cast<int>().Where(i => i < _resultRows.Count).Select(i => _resultRows[i]).ToList();

    private ListQuery ReadQuery() => new(_words.Text.Trim(), _posterBox.Text.Trim(), _groupBox.Text.Trim(), _settings.SearchMaxDays);

    /// <summary>All posts of a poster, on the search engines.</summary>
    private void SearchPoster(string poster)
    {
        if (poster.Length == 0) return;
        _words.Clear(); _groupBox.Clear();
        _posterBox.Text = new ListQuery("", poster).PosterKey;
        _tabs.Activate(SearchTab);
        _ = SearchWordsAsync(false);
    }

    private async Task SearchWordsAsync(bool more)
    {
        if (!more && SearchRequest.IsLink(_words.Text)) { string link = _words.Text; _words.Clear(); Open([link]); return; }
        var query = more ? _lastQuery : ReadQuery();
        if (query.IsEmpty || (more && _next.Count == 0)) return;
        var engines = _settings.ActiveEngines;
        if (!engines.Exists(e => e.Kind != EngineKind.WebPage)) { _resultInfo.Text = "No search engine for the list is active. Click Engines to set one up."; return; }
        _wordStop?.Cancel();
        using var stop = _wordStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var next = more ? new Dictionary<string, int>(_next) : null;
        if (!more) { _found.Clear(); _next.Clear(); _sources.Clear(); _resultText = ""; ShowResults(); }
        _resultInfo.Text = "Searching ...";
        try
        {
            var answers = await new SiteSearch(SearchJob.Http).ListAsync(engines, query, next, stop.Token);
            if (stop != _wordStop || _closing) return;
            _lastQuery = query;
            var known = _found.Select(x => (x.Engine, x.Id)).ToHashSet();
            foreach (var r in answers)
            {
                _found.AddRange(r.Items.Where(x => known.Add((x.Engine, x.Id))));
                if (r.Error.Length > 0) Log($"Search on {r.Asked}: {r.Error}"); // stays in _next, so More tries again
                else if (r.Next >= 0) _next[r.Asked] = r.Next; else _next.Remove(r.Asked);
                foreach (var message in r.Messages)
                    Log($"Search on {r.Asked}: {message}");
                int count = _found.Count(x => x.Engine == r.Engine);
                _sources[r.Asked] = r.Error.Length > 0 ? $"{r.Asked}: {r.Error}" : (r.Total >= 0 ? $"{r.Engine}: {count:N0} of {r.Total:N0}" : $"{r.Engine}: {count:N0}") + (r.Asked != r.Engine ? $" (for {r.Asked}, ages are rough)" : "");
            }
            _resultText = string.Join("     ", _sources.Values);
            ShowResults();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) { _resultInfo.Text = "Search: " + e.Message; Log("Search: " + e.Message); }
        finally { if (stop == _wordStop) _wordStop = null; }
    }

    private void ShowResults()
    {
        var list = _found.Where(r => !_completeOnly.Checked || r.Complete != false);
        var sorted = _resultSort switch
        {
            1 => Order(list, r => r.Size, _resultDown), 2 => Order(list, r => r.Files, _resultDown), 3 => Order(list, r => r.Complete, _resultDown), 4 => Order(list, r => r.Date, !_resultDown),
            var c => _resultDown ? list.OrderByDescending(Key, StringComparer.OrdinalIgnoreCase) : list.OrderBy(Key, StringComparer.OrdinalIgnoreCase),
        };
        string Key(SiteResult r) => _resultSort == 5 ? r.Group : _resultSort == 6 ? r.Poster : _resultSort == 7 ? r.Engine : r.Name;
        List<SiteResult> rows = [.. sorted];
        _results.KeepPlace(r => (object)(r < _resultRows.Count ? _resultRows[r] : r), () =>
        {
            _resultRows = rows;
            _results.SelectedIndices.Clear();
            _results.SetCount(rows.Count);
        });
        _resultInfo.Text = _resultText + (_resultRows.Count < _found.Count ? $", {_resultRows.Count:N0} shown" : "");
    }

    private Cell ResultCell(int row, int column)
    {
        if (row >= _resultRows.Count) return new Cell("");
        var r = _resultRows[row];
        var age = DateTime.UtcNow - r.Date;
        return column switch
        {
            0 => Known.Has(r) ? new Cell("\u2713 " + r.Name, Color: Color.Gray) : new Cell(r.Name), 1 => new Cell(Format.Size(r.Size)), 2 => new Cell(r.Files > 0 ? $"{r.Files}" : ""), 3 => r.Complete is not { } c ? new Cell("?", Color: Color.Gray) : new Cell(c ? "Yes" : "No", Color: c ? Color.SeaGreen : Color.Firebrick),
            4 => new Cell(age.TotalDays < 1 ? $"{Math.Max(0, age.TotalHours):0.0}h" : $"{age.TotalDays:0}d"), 5 => new Cell(r.Group), 6 => new Cell(r.Poster), _ => new Cell(r.Engine),
        };
    }

    private async void DownloadResults()
    {
        var chosen = SelectedResults();
        if (chosen.Count == 0 || (chosen.Count > 20 && MessageBox.Show(this, $"Download {chosen.Count} posts?", Text, MessageBoxButtons.OKCancel) != DialogResult.OK)) return;
        int added = 0;
        var again = new List<NzbJob>();
        await EachNzbAsync(chosen, async (r, xml) =>
        {
            var job = await Task.Run(() => NzbParser.Parse(xml, r.Title));
            while (_switching) await Task.Delay(200);
            if (Known.Find(job) is not null) { again.Add(job); return; }
            AddJob(job);
            added++;
            Log($"Added {job.Name}");
        });
        if (_closing) return;
        added += AddJobs(again);
        if (added > 0) _resultInfo.Text = added == 1 ? "1 download added" : $"{added} downloads added";
        Tick();
    }

    private async void SaveResults()
    {
        var chosen = SelectedResults();
        if (chosen.Count == 0) return;
        using var d = new FolderBrowserDialog { Description = "Folder for the NZB files", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        await EachNzbAsync(chosen, async (r, xml) =>
        {
            string name = Path.Combine(d.SelectedPath, NzbParser.SafeName(r.Title, "post")), path = name + ".nzb";
            for (int n = 2; File.Exists(path); n++) path = $"{name} ({n}).nzb";
            await File.WriteAllTextAsync(path, xml);
        });
    }

    private async Task EachNzbAsync(List<SiteResult> chosen, Func<SiteResult, string, Task> action)
    {
        var failed = new List<string>();
        foreach (var r in chosen)
        {
            _resultInfo.Text = "Getting " + r.Name;
            try { await action(r, await new SiteSearch(SearchJob.Http).NzbAsync(r, _stop.Token)); }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            catch (Exception e) { failed.Add(r.Name); Log($"NZB {r.Name}: {e.Message}"); }
            if (_closing) return;
        }
        _resultInfo.Text = _resultText;
        if (failed.Count > 0) MessageBox.Show(this, "The site did not deliver these NZBs:\n\n" + string.Join("\n", failed.Take(10)), Text);
    }

    private void TickSearch()
    {
        bool on = _results.SelectedIndices.Count > 0;
        foreach (var b in _needResult) if (b.Enabled != on) b.Enabled = on;
        bool more = _next.Count > 0 && _wordStop is null;
        if (_moreButton.Enabled != more) _moreButton.Enabled = more;
    }
}
