using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>The list of search engines: add, edit, test, switch on and off, delete.</summary>
public sealed class EnginesDialog : Form
{
    private readonly FastList _list = new(("Active", 55, false), ("Name", 130, false), ("Type", 170, false), ("Address", 270, false), ("Status", 390, false));
    private readonly AppSettings _settings;
    private readonly List<EngineEntry> _engines;
    private readonly CancellationTokenSource _stop = new();

    public EnginesDialog(AppSettings s)
    {
        _settings = s;
        _engines = s.SearchEngines ??= [];
        Text = "Search engines"; ClientSize = new Size(1050, 340); MinimumSize = new Size(600, 260); StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false; MaximizeBox = MinimizeBox = false;
        Button B(string text, Action action) { var b = new Button { Text = text, AutoSize = true }; b.Click += (_, _) => action(); return b; }
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(6) };
        bar.Controls.AddRange([B("Add ...", () => Edit(null)), B("Edit ...", () => { if (Selected() is [var e, ..]) Edit(e); }), B("On / off", Switch), B("Test", () => { foreach (var e in Selected()) _ = TestAsync(e); }),
            B("Delete", Delete), B("Restore defaults", Restore), close]);
        _list.GetCell = (r, c) =>
        {
            if (r >= _engines.Count) return new Cell("");
            var e = _engines[r];
            Color? color = e.Enabled ? null : Color.Gray;
            return c switch { 0 => new Cell(e.Enabled ? "Yes" : "No", Color: color), 1 => new Cell(e.Name, Color: color), 2 => new Cell(TypeName(e.Kind), Color: color), 3 => new Cell(e.Address, Color: color),
                _ => e.TestResult.Length > 0 ? new Cell(e.TestResult, Color: e.TestResult.StartsWith("Error") ? Color.Firebrick : Color.SeaGreen) : new Cell(e.AccountText, Color: Color.Gray) };
        };
        _list.RowDoubleClick += () => { if (Selected() is [var e, ..]) Edit(e); };
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) Delete(); };
        Controls.AddRange([_list, bar]);
        _list.BringToFront();
        CancelButton = close;
        FormClosed += (_, _) => { _stop.Cancel(); _settings.Save(); };
        _list.SetCount(_engines.Count);
    }

    internal static string TypeName(EngineKind k) => k switch { EngineKind.Newznab => "Newznab indexer", EngineKind.WebPage => "Web page (NZB links)", EngineKind.NzbIndex => "NZBIndex", EngineKind.Binsearch => "Binsearch", EngineKind.NzbKing => "NZBKing (free account)", _ => k.ToString() };
    private List<EngineEntry> Selected() => _list.SelectedIndices.Cast<int>().Where(i => i < _engines.Count).Select(i => _engines[i]).ToList();
    private void Changed() { _list.SetCount(_engines.Count); _settings.Save(); }

    private void Edit(EngineEntry? entry)
    {
        var e = entry ?? new EngineEntry();
        using var d = new EngineDialog(e, entry is null, _engines.Where(x => x != e).Select(x => x.Name).ToList());
        if (d.ShowDialog(this) != DialogResult.OK) return;
        if (entry is null) _engines.Add(e);
        Changed();
        _ = TestAsync(e);
    }

    private void Switch()
    {
        var chosen = Selected();
        if (chosen.Count == 0) return;
        bool on = !chosen[0].Enabled;
        chosen.ForEach(e => e.Enabled = on);
        Changed();
    }

    private void Delete()
    {
        var chosen = Selected();
        if (chosen.Count == 0 || MessageBox.Show(this, $"Delete {string.Join(", ", chosen.Select(e => e.Name))}?", Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        _engines.RemoveAll(chosen.Contains);
        _list.SelectedIndices.Clear();
        Changed();
    }

    /// <summary>Brings deleted or changed built-in engines back, the user's own ones stay.</summary>
    private void Restore()
    {
        foreach (var d in SearchEngine.Defaults)
            if (_engines.FindIndex(e => e.Name == d.Name) is >= 0 and var i) { var (old, fresh) = (_engines[i], EngineEntry.From(d, _engines[i].Enabled)); if (old.Kind == d.Kind) (fresh.User, fresh.KeyProtected, fresh.LastUsed) = (old.User, old.KeyProtected, old.LastUsed); _engines[i] = fresh; } else _engines.Add(EngineEntry.From(d, d.DefaultEnabled));
        Changed();
    }

    private async Task TestAsync(EngineEntry e)
    {
        e.TestResult = "Testing ...";
        _list.Invalidate();
        try { e.TestResult = await new SiteSearch(SearchJob.Http).TestAsync(e.ToEngine(), _stop.Token); }
        catch (Exception x) { e.TestResult = "Error: " + (x is TaskCanceledException ? "no answer in time" : x.Message); }
        if (!IsDisposed) _list.Invalidate();
    }
}

public sealed class EngineDialog : FormDialog
{
    private static readonly EngineKind[] Kinds = [EngineKind.Newznab, EngineKind.WebPage, EngineKind.NzbIndex, EngineKind.Binsearch, EngineKind.NzbKing,
    ];

    public EngineDialog(EngineEntry e, bool isNew, List<string> otherNames) : base(isNew ? "Add search engine" : "Edit search engine")
    {
        var type = Row("Type", new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 });
        foreach (var k in Kinds) type.Items.Add(EnginesDialog.TypeName(k));
        var name = Row("Name", new TextBox { Text = e.Name });
        var address = Row("Address", new TextBox { Text = e.Address });
        var user = Row("User name", new TextBox { Text = e.User });
        var key = Row("API key / password", new TextBox { UseSystemPasswordChar = true });
        var pattern = Row("Link pattern", new TextBox { Text = e.LinkPattern, PlaceholderText = "href=\"/nzb/(.+?)\"" });
        var nzb = Row("NZB address", new TextBox { Text = e.NzbAddress, PlaceholderText = "https://example.com/download/{id}.nzb" });
        var note = Row("", new Label { AutoSize = true, MaximumSize = new Size(370, 0), ForeColor = Color.DimGray, Margin = new Padding(3, 6, 3, 3) });
        void Show()
        {
            var kind = Kinds[type.SelectedIndex];
            user.Enabled = kind == EngineKind.NzbKing;
            key.Enabled = kind is EngineKind.Newznab or EngineKind.NzbKing;
            key.PlaceholderText = !key.Enabled ? "" : e.KeyProtected is not null ? "saved, leave empty to keep" : kind == EngineKind.Newznab ? "from your account page at the indexer" : "password of your account";
            pattern.Enabled = nzb.Enabled = kind == EngineKind.WebPage;
            address.PlaceholderText = kind == EngineKind.WebPage ? "https://example.com/search?q={q}" : "https://example.com";
            note.Text = kind switch
            {
                EngineKind.Newznab => "Works with most indexers. Address and key are in your account there, often under \"API\".",
                EngineKind.NzbKing => $"Long retention. Needs a free account from nzbking.com. The site deletes accounts after {NzbKing.AccountDays} days without use: while this engine is on, nzbleecher uses the account once a week by itself.",
                EngineKind.WebPage => "For NZB links only. {q} is replaced by the header, {words} by the header with spaces for dots. The link pattern is a regular expression, its first group replaces {id} in the NZB address.",
                _ => "Built-in site. Change the address if the site moves.",
            };
        }
        type.SelectedIndexChanged += (_, _) => Show();
        type.SelectedIndex = Array.IndexOf(Kinds, e.Kind);
        FormClosing += (_, a) =>
        {
            if (DialogResult != DialogResult.OK) return;
            var fresh = new SearchEngine(name.Text.Trim(), Kinds[type.SelectedIndex], address.Text.Trim(), "", pattern.Text.Trim(), nzb.Text.Trim());
            string? problem = fresh.Problem() ?? (otherNames.Contains(fresh.Name, StringComparer.OrdinalIgnoreCase) ? "There is already an engine with this name." : null);
            if (problem is not null) { MessageBox.Show(this, problem, Text); a.Cancel = true; return; }
            (e.Name, e.Kind, e.Address, e.LinkPattern, e.NzbAddress) = (fresh.Name, fresh.Kind, fresh.Address, fresh.LinkPattern, fresh.NzbAddress);
            bool account = e.Kind == EngineKind.NzbKing;
            string secret = account ? key.Text : key.Text.Trim(); // a password can have spaces
            if (account && (user.Text.Trim() != e.User || secret.Length > 0)) (e.LastUsed, e.Enabled) = (null, true); // a new account: switch on
            e.User = account ? user.Text.Trim() : "";
            if (secret.Length > 0) e.Key = secret;
        };
    }
}
