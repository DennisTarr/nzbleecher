using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>DynaSearch, in the code SavedSearch: repeated by themselves, new posts are listed or downloaded.</summary>
public sealed partial class MainForm
{
    private const int WatchTab = 5;
    /// <summary>More new posts than this at once are only listed: the words are probably too general.</summary>
    private const int MostDownloads = 20;
    private const int MostTries = 4;
    private readonly FastList _watches = new(("Active", 55, false), ("Search words", 330, false), ("Poster", 150, false), ("Newsgroup", 170, false), ("Size", 130, false), ("New posts are", 110, false), ("Last check", 110, false), ("Result", 420, false));
    private readonly FastList _matchList = new(("Post", 620, false), ("Size", 90, true), ("Files", 50, true), ("Age", 60, true), ("State", 130, false), ("Group", 190, false), ("Poster", 170, false), ("Engine", 90, false), ("Found by", 200, false));
    private readonly MatchStore _matchStore = new(Path.Combine(AppSettings.Folder, "searches.db"));
    private List<SearchMatch> _matches = [];
    private readonly List<ToolButton> _needWatch = [], _needMatch = [];
    private readonly List<SavedSearch> _checkQueue = [];
    private readonly DateTime _startTime = DateTime.Now;
    private bool _checking;

    private void BuildWatchTab()
    {
        _matches = _matchStore.Load();
        ToolButton OnWatch(string text, char symbol, Color color, string tip, Action<List<SavedSearch>> action, bool tall = false) { var b = Tool(text, symbol, color, tip, () => action(SelectedWatches()), tall); _needWatch.Add(b); return b; }
        ToolButton OnMatch(string text, char symbol, Color color, string tip, Action action, bool tall = false) { var b = Tool(text, symbol, color, tip, action, tall); b.Width = 106; _needMatch.Add(b); return b; }
        var page = new Panel { Dock = DockStyle.Fill };
        var top = new Panel { Dock = DockStyle.Top, Height = Math.Clamp(_settings.WatchHeight, 60, 700) };
        top.SizeChanged += (_, _) => _settings.WatchHeight = top.Height;
        top.Controls.Add(_watches);
        page.Controls.AddRange([_matchList, new Splitter { Dock = DockStyle.Top, Height = 4, BackColor = Color.FromArgb(200, 215, 232) }, top]);
        _matchList.BringToFront();
        AddTab("DynaSearch", page, Bar(
            Tool("Add", '\uE710', Green, "Add a DynaSearch: words that are searched again and again", () => EditWatch(null, new SavedSearch()), true),
            OnWatch("Edit", '\uE70F', Blue, "Change the selected search (double click)", s => EditWatch(s[0], s[0]), true),
            OnWatch("On / Off", '\uE7E8', Orange, "Switch the selected searches on or off", s => { bool on = !s[0].Enabled; s.ForEach(x => x.Enabled = on); _settings.Save(); }, true),
            Tool("Check now", '\uE72C', Blue, "Check the selected searches now, or all active ones", () => CheckNow(SelectedWatches() is { Count: > 0 } s ? s : _settings.SavedSearches.Where(x => x.Enabled)), true),
            OnWatch("Delete", '\uE74D', Color.Firebrick, "Delete the selected searches and what they found", DeleteWatches, true),
            Pair(OnMatch("Download", '\uE896', Blue, "Download the selected posts (Enter, double click)", DownloadMatches), OnMatch("Ignore", '\uE711', Dark, "Take the selected posts off the list, they are not found again (Del)", () => IgnoreMatches(SelectedMatches()))),
            Tool("Clear", '\uEA99', Orange, "Empty the list of found posts, they are not found again", () => { if (_matches.Count > 0 && MessageBox.Show(this, "Take all posts off this list? They are not found again.", Text, MessageBoxButtons.OKCancel) == DialogResult.OK) IgnoreMatches([.. _matches]); }, true)));
        _watches.GetCell = WatchCell;
        _watches.RowDoubleClick += () => { if (SelectedWatches() is [var s, ..]) EditWatch(s, s); };
        _matchList.GetCell = MatchCell;
        _matchList.RowDoubleClick += DownloadMatches;
        _matchList.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Enter or Keys.Delete)) return;
            e.Handled = true;
            if (e.KeyCode == Keys.Enter) DownloadMatches(); else IgnoreMatches(SelectedMatches());
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Download", null, (_, _) => DownloadMatches());
        menu.Items.Add("Ignore", null, (_, _) => IgnoreMatches(SelectedMatches()));
        menu.Items.Add("Copy name", null, (_, _) => Copy(string.Join(Environment.NewLine, SelectedMatches().Select(m => m.Name))));
        menu.Opening += (_, e) => e.Cancel = _matchList.SelectedIndices.Count == 0;
        _matchList.ContextMenuStrip = menu;
    }

    private List<SavedSearch> SelectedWatches() => _watches.SelectedIndices.Cast<int>().Where(i => i < _settings.SavedSearches.Count).Select(i => _settings.SavedSearches[i]).ToList();
    private List<SearchMatch> SelectedMatches() => _matchList.SelectedIndices.Cast<int>().Where(i => i < _matches.Count).Select(i => _matches[i]).ToList();

    private Cell WatchCell(int row, int column)
    {
        if (row >= _settings.SavedSearches.Count) return new Cell("");
        var s = _settings.SavedSearches[row];
        Color? color = s.Enabled ? null : Color.Gray;
        return column switch
        {
            0 => new Cell(s.Enabled ? "Yes" : "No", Color: color), 1 => new Cell(s.Words, Color: color), 2 => new Cell(s.Poster, Color: color), 3 => new Cell(s.Group, Color: color),
            4 => new Cell((s.MinMb, s.MaxMb) switch { (0, 0) => "any", (var a, 0) => $"from {a:N0} MB", (0, var b) => $"up to {b:N0} MB", var (a, b) => $"{a:N0} - {b:N0} MB" }, Color: color),
            5 => new Cell(s.Download ? "downloaded" : "listed", Color: color), 6 => new Cell(s.LastCheck is { } d ? $"{d.ToLocalTime():dd.MM. HH:mm}" : "never", Color: color),
            _ => new Cell(s.Status, Color: s.Status.StartsWith("Error") ? Color.Firebrick : color),
        };
    }

    private Cell MatchCell(int row, int column)
    {
        if (row >= _matches.Count) return new Cell("");
        var m = _matches[row];
        double days = (DateTime.UtcNow - m.Posted).TotalDays;
        return column switch
        {
            0 => new Cell(m.Name), 1 => new Cell(Format.Size(m.Size)), 2 => new Cell(m.Files > 0 ? $"{m.Files}" : ""), 3 => new Cell(days < 1 ? $"{Math.Max(0, days * 24):0.0}h" : $"{days:0}d"),
            4 => m.State switch { MatchState.New => new Cell("New", Color: Color.FromArgb(0, 70, 160)), MatchState.Added => new Cell("Download added", Color: Color.SeaGreen), MatchState.Had => new Cell("Already there", Color: Color.Gray), _ => new Cell("Failed, see Log", Color: Color.Firebrick) },
            5 => new Cell(m.Group), 6 => new Cell(m.Poster), 7 => new Cell(m.Engine), _ => new Cell(_settings.SavedSearches.Find(s => s.Id == m.Search)?.Title ?? ""),
        };
    }

    /// <summary>From the Search tab: the words there become a DynaSearch.</summary>
    private void SaveSearch()
    {
        var q = ReadQuery();
        EditWatch(null, new SavedSearch { Words = SearchRequest.IsLink(q.Words) ? "" : q.Words, Poster = q.Poster, Group = q.Group });
    }

    private void EditWatch(SavedSearch? known, SavedSearch s)
    {
        var before = (s.Words, s.Poster, s.Group, s.FirstDays);
        using var d = new SavedSearchDialog(s, known is null);
        if (d.ShowDialog(this) != DialogResult.OK) return;
        if (known is null) _settings.SavedSearches.Add(s);
        if (known is null || before != (s.Words, s.Poster, s.Group, s.FirstDays)) { s.Start = DateTime.UtcNow.AddDays(-s.FirstDays); s.LastCheck = null; }
        _settings.Save();
        _tabs.Activate(WatchTab);
        if (s.Enabled) CheckNow([s]);
    }

    private void DeleteWatches(List<SavedSearch> chosen)
    {
        if (chosen.Count == 0 || MessageBox.Show(this, $"Delete {(chosen.Count == 1 ? $"the search \"{chosen[0].Title}\"" : $"{chosen.Count} searches")} and the list of what was found?", Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        foreach (var s in chosen) { _settings.SavedSearches.Remove(s); _checkQueue.Remove(s); _matchStore.Forget(s.Id); _matches.RemoveAll(m => m.Search == s.Id); }
        _watches.SelectedIndices.Clear();
        _settings.Save();
    }

    private void IgnoreMatches(List<SearchMatch> chosen)
    {
        if (chosen.Count == 0) return;
        _matchStore.Ignore(chosen);
        _matches.RemoveAll(chosen.Contains);
        _matchList.SelectedIndices.Clear();
    }

    private async void DownloadMatches()
    {
        var chosen = SelectedMatches();
        if (chosen.Count == 0 || (chosen.Count > 20 && MessageBox.Show(this, $"Download {chosen.Count} posts?", Text, MessageBoxButtons.OKCancel) != DialogResult.OK)) return;
        if (chosen is [var one] && one.ToResult() is null)
        {   // the engine has no address for the NZB, so it must be searched again
            _posterBox.Clear(); _groupBox.Clear();
            _words.Text = one.Name;
            _tabs.Activate(SearchTab);
            _ = SearchWordsAsync(false);
            return;
        }
        var again = new List<(SearchMatch Match, NzbJob Job)>();
        foreach (var m in chosen)
        {
            if (await GetMatchAsync(m) is { } job)
                if (Known.Find(job) is null) { AddJob(job); SetState(m, MatchState.Added); Log($"Added {job.Name}"); } else again.Add((m, job));
            if (_closing) return;
        }
        bool added = AddJobs(again.ConvertAll(a => a.Job)) > 0;
        foreach (var (m, _) in again) SetState(m, added ? MatchState.Added : MatchState.Had);
        Tick();
    }

    private void SetState(SearchMatch m, MatchState state)
    {
        m.State = state;
        if (!_closing && _matches.Contains(m)) _matchStore.Save(m); // it can be ignored or deleted by now
    }

    /// <summary>The download for a match. Null when it did not work, the match then has the state Failed.</summary>
    private async Task<NzbJob?> GetMatchAsync(SearchMatch m)
    {
        try
        {
            var r = m.ToResult() ?? throw new InvalidOperationException("the engine gave no address for the NZB, please search again");
            string xml = await new SiteSearch(SearchJob.Http).NzbAsync(r, _stop.Token);
            var job = await Task.Run(() => NzbParser.Parse(xml, m.Name));
            while (_switching) await Task.Delay(200);
            return _closing ? null : job;
        }
        catch (Exception) when (_closing) { return null; }
        catch (Exception e) { m.Tries++; SetState(m, MatchState.Failed); Log($"NZB {m.Name}: {e.Message}"); return null; }
    }

    // ---- checks --------------------------------------------------------------------------------------------------

    private void CheckNow(IEnumerable<SavedSearch> searches)
    {
        foreach (var s in searches.Where(s => !_checkQueue.Contains(s)).ToList()) { _checkQueue.Add(s); s.Status = "Waiting"; }
        if (!_checking) _ = CheckAsync();
    }

    private void TickWatch()
    {
        _watches.SetCount(_settings.SavedSearches.Count);
        _matchList.SetCount(_matches.Count);
        bool watch = _watches.SelectedIndices.Count > 0, match = _matchList.SelectedIndices.Count > 0;
        foreach (var b in _needWatch) if (b.Enabled != watch) b.Enabled = watch;
        foreach (var b in _needMatch) if (b.Enabled != match) b.Enabled = match;
        int fresh = _matches.Count(m => m.State == MatchState.New);
        _tabs.SetTitle(WatchTab, fresh > 0 ? $"DynaSearch  [ {fresh} new ]" : "DynaSearch");
        if (DateTime.Now - _startTime < TimeSpan.FromSeconds(20)) return; // the network may not be ready when the program starts with Windows
        var every = TimeSpan.FromMinutes(Math.Max(15, _settings.WatchMinutes));
        var due = _settings.SavedSearches.Where(s => s.Enabled && DateTime.UtcNow - s.Tried > every && !(DateTime.UtcNow - s.LastCheck < every)).ToList();
        if (due.Count > 0) CheckNow(due);
    }

    /// <summary>One search after the other, with a pause: most sites dislike many requests at once.</summary>
    private async Task CheckAsync()
    {
        _checking = true;
        try
        {
            while (_checkQueue.Count > 0 && !_closing)
            {
                var s = _checkQueue[0];
                s.Tried = DateTime.UtcNow;
                s.Status = "Searching ...";
                try { await CheckOneAsync(s); }
                catch (Exception) when (_closing) { return; }
                catch (Exception e) { s.Status = "Error: " + e.Message; Log($"DynaSearch {s.Title}: {e.Message}"); }
                _checkQueue.Remove(s);
                if (_checkQueue.Count > 0) await Task.Delay(2000, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally { _checking = false; }
    }

    private async Task CheckOneAsync(SavedSearch s)
    {
        var engines = _settings.ActiveEngines.Where(e => e.Kind is not (EngineKind.WebPage or EngineKind.NzbKing) && (_settings.WatchFreeSites || e.Kind is not (EngineKind.NzbIndex or EngineKind.Binsearch))).ToList();
        if (engines.Count == 0) { s.Status = "Error: add a Newznab indexer, or allow NZBIndex and Binsearch in Settings > DynaSearch"; return; }
        var (found, errors) = await s.CheckAsync(new SiteSearch(SearchJob.Http), engines, _matchStore.Keys(s.Id), DateTime.UtcNow, _stop.Token);
        if (_closing || !_settings.SavedSearches.Contains(s)) return;
        var load = _matches.Where(m => m.Search == s.Id && m.State == MatchState.Failed && m.Tries < MostTries && m.ToResult() is not null).ToList();
        int had = 0;
        foreach (var r in found)
        {
            var m = SearchMatch.From(s, r);
            if (Known.Has(r)) { m.State = MatchState.Had; had++; } else load.Add(m);
            _matches.Insert(0, m);
            _matchStore.Save(m);
        }
        _matchStore.Prune(s.Id, (s.LastCheck ?? s.Start).AddDays(-10));
        int added = 0;
        string note = "";
        if (s.Download)
        {
            if (load.Count > MostDownloads) note = $", {load.Count} are too many to download by themselves, please choose";
            else
                foreach (var m in load)
                {
                    if (await GetMatchAsync(m) is not { } job) { if (_closing) return; continue; }
                    if (!_matches.Contains(m)) continue;
                    if (Known.Find(job) is not null) { SetState(m, MatchState.Had); had++; continue; }
                    AddJob(job);
                    SetState(m, MatchState.Added);
                    added++;
                }
        }
        int fresh = Math.Max(0, found.Count - had);
        s.Status = (errors.Count > 0 ? "Error: " + string.Join(", ", errors) + ". " : "") + (fresh == 0 ? "Nothing new" : $"{fresh} new") + (had > 0 ? $", {had} already there" : "") + (added > 0 ? $", {added} download{(added == 1 ? "" : "s")} added" : "") + note;
        if (found.Count + added + errors.Count > 0) Log($"DynaSearch {s.Title}: {s.Status}");
        _settings.Save();
    }
}

public sealed class SavedSearchDialog : FormDialog
{
    public SavedSearchDialog(SavedSearch s, bool isNew) : base(isNew ? "New DynaSearch" : "Edit DynaSearch")
    {
        var words = Row("Search words", new TextBox { Text = s.Words, PlaceholderText = "subsplease 1080p -batch" });
        var poster = Row("Poster", new TextBox { Text = s.Poster });
        var group = Row("Newsgroup", new TextBox { Text = s.Group, PlaceholderText = "any, a.b. works" });
        var min = Row("At least (MB)", Number(s.MinMb, 0, 1_000_000));
        var max = Row("At most (MB, 0 = any)", Number(s.MaxMb, 0, 1_000_000));
        var action = Row("New posts", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 });
        action.Items.AddRange(["only list them", "download them"]);
        action.SelectedIndex = s.Download ? 1 : 0;
        var days = Row("Start with the last (days)", Number(s.FirstDays, 0, 3000));
        var on = Row("Active", new CheckBox { Checked = s.Enabled });
        Row("", new Label { AutoSize = true, MaximumSize = new Size(370, 0), ForeColor = Color.DimGray, Margin = new Padding(3, 6, 3, 3),
            Text = "All words must be in the name. -word leaves posts with it out, \"two words\" must stand together. Incomplete posts and posts you already have are never downloaded." });
        FormClosing += (_, e) =>
        {
            if (DialogResult != DialogResult.OK) return;
            string? problem = words.Text.Trim().Length + poster.Text.Trim().Length == 0 ? "Please enter search words or a poster."
                : max.Value > 0 && max.Value < min.Value ? "The largest size is smaller than the smallest." : null;
            if (problem is not null) { MessageBox.Show(this, problem, Text); e.Cancel = true; return; }
            (s.Words, s.Poster, s.Group, s.MinMb, s.MaxMb, s.Download, s.FirstDays, s.Enabled) = (words.Text.Trim(), poster.Text.Trim(), group.Text.Trim(), (int)min.Value, (int)max.Value, action.SelectedIndex == 1, (int)days.Value, on.Checked);
        };
    }
}
