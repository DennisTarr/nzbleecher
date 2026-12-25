namespace NzbLeecher.App;

/// <summary>Simple two column dialog.</summary>
public class FormDialog : Form
{
    protected readonly TableLayoutPanel Grid = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Padding = new Padding(10) };

    protected FormDialog(string title)
    {
        Text = title; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 380));
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var bar = new FlowLayoutPanel { Anchor = AnchorStyles.Right, AutoSize = true, Padding = new Padding(8) };
        bar.Controls.AddRange([ok, cancel]);
        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        stack.Controls.AddRange([Grid, bar]);
        Controls.Add(stack);
        AcceptButton = ok; CancelButton = cancel;
    }

    protected static NumericUpDown Number(int v, int min, int max) => new() { Minimum = min, Maximum = max, Value = Math.Clamp(v, min, max), Width = 90 };

    protected T Row<T>(string label, T control) where T : Control
    {
        Grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 12, 3) });
        control.Anchor = control is TextBox ? AnchorStyles.Left | AnchorStyles.Right : AnchorStyles.Left;
        Grid.Controls.Add(control);
        return control;
    }
}

public sealed class ServerDialog : FormDialog
{
    public ServerDialog(ServerEntry s, bool isNew, bool searches) : base(isNew ? "Add server" : "Edit server")
    {
        var host = Row("Server", new TextBox { Text = s.Host });
        var port = Row("Port", Number(s.Port, 1, 65535));
        var tls = Row("Encrypted (TLS)", new CheckBox { Checked = s.UseTls });
        tls.CheckedChanged += (_, _) => { if (port.Value is 119 or 563) port.Value = tls.Checked ? 563 : 119; };
        var user = Row("User name", new TextBox { Text = s.User });
        var pass = Row("Password", new TextBox { UseSystemPasswordChar = true, PlaceholderText = s.Password.Length > 0 ? "saved, leave empty to keep" : "" });
        var conn = Row("Connections", Number(s.Connections, 1, 100));
        var on = Row("Active", new CheckBox { Checked = s.Enabled });
        var search = Row("Use for headers and search", new CheckBox { Checked = searches });
        var searchConn = Row("Connections for headers", Number(s.SearchConnections, 1, 50));
        searchConn.Enabled = search.Checked;
        search.CheckedChanged += (_, _) => searchConn.Enabled = search.Checked;
        FormClosing += (_, e) =>
        {
            if (DialogResult != DialogResult.OK) return;
            string name = host.Text.Trim();
            if (Uri.CheckHostName(name) == UriHostNameType.Unknown) { MessageBox.Show(this, "Please enter a server name such as news.example.com", Text); e.Cancel = true; return; }
            s.Host = name; s.Port = (int)port.Value; s.UseTls = tls.Checked; s.User = user.Text.Trim();
            if (pass.Text.Length > 0) s.Password = pass.Text;
            s.Connections = (int)conn.Value; s.Enabled = on.Checked; s.TestResult = "";
            s.HeaderSearch = search.Checked; s.SearchConnections = (int)searchConn.Value;
        };
    }
}

/// <summary>The one password list: filled from NZBs and by hand, tried from top to bottom when unpacking.</summary>
public sealed class PasswordDialog : Form
{
    private readonly FastList _list = new(("Password", 230, false), ("From", 270, false), ("Added", 85, false), ("Last used", 85, false));
    private readonly TextBox _new = new() { Width = 320, PlaceholderText = "Add password" };
    private readonly AppSettings _settings;
    private List<ArchivePassword> _rows = [];
    public bool Added { get; private set; }

    public PasswordDialog(AppSettings s)
    {
        _settings = s;
        Text = "Archive passwords"; ClientSize = new Size(700, 380); MinimumSize = new Size(500, 260); StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false; MaximizeBox = MinimizeBox = false;
        var add = new Button { Text = "Add", AutoSize = true };
        var delete = new Button { Text = "Delete selected", AutoSize = true };
        var import = new Button { Text = "Import ...", AutoSize = true };
        import.Click += (_, _) => Import();
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };
        add.Click += (_, _) => Add();
        delete.Click += (_, _) => Delete();
        _new.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; Add(); } };
        _new.Margin = new Padding(3, 5, 3, 3);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(6) };
        bar.Controls.AddRange([_new, add, import, delete, close]);
        _list.GetCell = (r, c) => r >= _rows.Count ? new Cell("") : c switch
        { 0 => new Cell(_rows[r].Value), 1 => new Cell(_rows[r].Source), 2 => new Cell($"{_rows[r].Added:d}"), _ => new Cell(_rows[r].Untried ? "" : $"{_rows[r].LastUsed:d}") };
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) Delete(); };
        Controls.AddRange([_list, bar]);
        _list.BringToFront();
        CancelButton = close;
        Reload();
    }

    private void Reload() { _list.SelectedIndices.Clear(); _rows = _settings.PasswordList(); _list.SetCount(_rows.Count); }

    private void Add()
    {
        if (_new.Text.Length == 0) return;
        _settings.Remember(_new.Text, "Added by hand");
        _settings.Save();
        _new.Clear();
        Added = true;
        Reload();
    }

    /// <summary>Takes over text files with one password per line.</summary>
    private void Import()
    {
        using var d = new OpenFileDialog { Title = "Import passwords, one per line", Filter = "Text files (*.txt;*.asc)|*.txt;*.asc|All files|*.*", Multiselect = true };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        int found = 0, added = 0;
        foreach (string path in d.FileNames)
            try
            {
                if (new FileInfo(path).Length > 5 << 20) throw new FormatException("The file is larger than 5 MB.");
                var words = NzbLeecher.Core.PasswordFile.Read(File.ReadAllBytes(path));
                if (words.Count > 500 && MessageBox.Show(this, $"{Path.GetFileName(path)} has {words.Count:N0} passwords. All of them are tried on a protected archive when no other password fits, so that can take long.\n\nImport them?", Text, MessageBoxButtons.OKCancel) != DialogResult.OK) continue;
                found += words.Count;
                added += _settings.Import(words, "Imported from " + Path.GetFileName(path));
            }
            catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException) { MessageBox.Show(this, $"{Path.GetFileName(path)}: {e.Message}", Text); }
        if (added > 0) { _settings.Save(); Added = true; Reload(); }
        if (found > 0) MessageBox.Show(this, $"{added:N0} passwords imported" + (found > added ? $", {found - added:N0} were already in the list" : ""), Text);
    }

    private void Delete()
    {
        _settings.Forget(_list.SelectedIndices.Cast<int>().Where(i => i < _rows.Count).Select(i => _rows[i]));
        _settings.Save();
        Reload();
    }
}

/// <summary>Search by hand, or check what a link contains.</summary>
public sealed class SearchDialog : FormDialog
{
    public NzbLeecher.Core.SearchRequest? Request { get; private set; }

    public SearchDialog() : base("Search for an NZB")
    {
        var link = Row("NZB link", new TextBox { PlaceholderText = "nzblnk:?... fills in the fields below" });
        var header = Row("Header", new TextBox());
        var title = Row("Title", new TextBox());
        var password = Row("Password", new TextBox());
        var groups = Row("Newsgroups", new TextBox { PlaceholderText = "a.b.example, a.b.other" });
        var date = Row("Date", new TextBox { PlaceholderText = "24.12.2026" });
        link.TextChanged += (_, _) =>
        {
            if (!NzbLeecher.Core.SearchRequest.IsLink(link.Text)) return;
            try
            {
                var r = NzbLeecher.Core.SearchRequest.Parse(link.Text);
                header.Text = r.Header; title.Text = r.Title; password.Text = r.Password; groups.Text = string.Join(", ", r.Groups);
                date.Text = r.Date is not { } d ? "" : r.ExactTime ? new DateTimeOffset(d).ToUnixTimeSeconds().ToString() : d.ToLocalTime().ToString("dd.MM.yyyy");
            }
            catch (FormatException) { }
        };
        FormClosing += (_, e) =>
        {
            if (DialogResult != DialogResult.OK) return;
            try { Request = NzbLeecher.Core.SearchRequest.Create(header.Text, title.Text, password.Text, groups.Text, date.Text); }
            catch (FormatException x) { MessageBox.Show(this, x.Message, Text); e.Cancel = true; }
        };
    }
}

public sealed class AskDialog : FormDialog
{
    private readonly TextBox _box;
    public string Value => _box.Text;
    public AskDialog(string title, string label, string value = "") : base(title) => _box = Row(label, new TextBox { Text = value });
}
