using Microsoft.Win32;

namespace NzbLeecher.App;

/// <summary>
/// All general settings, one page per topic. A new setting needs a property in AppSettings and one line here:
/// each field registers how it is written back when OK is pressed.
/// </summary>
public sealed class SettingsDialog : Form
{
    private readonly ListBox _topics = new() { Dock = DockStyle.Left, Width = 150, IntegralHeight = false, BorderStyle = BorderStyle.None, ItemHeight = 28, DrawMode = DrawMode.OwnerDrawFixed, BackColor = Color.FromArgb(240, 240, 240) };
    private readonly Panel _pages = new() { Dock = DockStyle.Fill, Padding = new Padding(16, 10, 10, 10), BackColor = SystemColors.Window };
    private readonly List<Action> _apply = [];
    // An own list: Windows changes the order of _pages.Controls when a page is shown the first time or comes to the front.
    private readonly List<TableLayoutPanel> _pageList = [];
    private TableLayoutPanel _page = null!;

    public SettingsDialog(AppSettings s, Action editPasswords)
    {
        Text = "Settings"; ClientSize = new Size(700, 460); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false; StartPosition = FormStartPosition.CenterParent;

        Page("Folders");
        var folder = PathField("Download folder", s.DownloadFolder, v => s.DownloadFolder = v);
        Check("Sort downloads into a subfolder named after the newsgroup", s.GroupSubfolder, v => s.GroupSubfolder = v);
        Note("Every download gets its own folder inside. Changes apply to new imports.");

        Page("NZB files");
        var watch = PathField("Import NZBs from folder", s.WatchFolder, v => s.WatchFolder = v);
        Note("New NZB files in this folder are imported automatically. Leave empty to switch off.");
        Check("Delete the NZB file when its download is finished", s.DeleteNzb, v => s.DeleteNzb = v);
        Note("It goes to the recycle bin. NZBs of failed downloads are kept.");
        var assoc = new Button { Text = "Open .nzb files with this program", AutoSize = true };
        assoc.Click += (_, _) => { Associate(); assoc.Enabled = false; };
        Wide(assoc);

        Page("Downloads");
        Check("Persistent download history", s.KeepHistory, v => s.KeepHistory = v);
        Note("Finished downloads stay in the Unpacker tab until you press Clear, also after a restart. Without the check mark they are forgotten at the next start.");
        Check("Clear in the Unpacker tab deletes all traces", s.ClearEverything, v => s.ClearEverything = v);
        Note("Besides the history also the log, finished link searches and the download names in the password list. The passwords and your files stay.");
        Check("Ask before removing unfinished downloads", s.ConfirmRemove, v => s.ConfirmRemove = v);
        Check("Start paused", s.StartPaused, v => s.StartPaused = v);
        NumberField("Pause below free disk space (GB)", s.MinFreeGb, 0, 10000, v => s.MinFreeGb = v);
        NumberField("Internet speed (Mbit/s)", s.LineMbit, 1, 100000, v => s.LineMbit = v);
        Note("The internet speed is the 100 % mark of the speed limit slider.");

        Page("Unpacking");
        Check("Unpack finished downloads", s.Unpack, v => s.Unpack = v);
        Check("Check the password with the first file and pause the download if none fits", s.CheckPasswordEarly, v => s.CheckPasswordEarly = v);
        Check("Delete archives after successful unpacking", s.DeleteArchives, v => s.DeleteArchives = v);
        Check("Delete PAR2 files after successful unpacking", s.DeletePar2, v => s.DeletePar2 = v);
        var passwords = new Button { Text = "Archive passwords ...", AutoSize = true };
        passwords.Click += (_, _) => editPasswords();
        Wide(passwords);
        NumberField("Delete passwords not used for (days, 0 = never)", s.PasswordDays, 0, 3650, v => s.PasswordDays = v);
        Note("Passwords from NZB files are added to the list automatically. All of them are tried before a download asks for one.");

        Page("NZB search");
        var links = new Button { AutoSize = true };
        void ShowLinks() => links.Text = LinkHandler.IsOurs ? "Give NZB links back to the previous program" : "Open NZB links (nzblnk) with this program";
        links.Click += (_, _) => { LinkHandler.Toggle(s); ShowLinks(); };
        ShowLinks();
        Wide(links);
        var engines = new Button { Text = "Search engines ...", AutoSize = true };
        engines.Click += (_, _) => { using var d = new EnginesDialog(s); d.ShowDialog(this); };
        Wide(engines);
        NumberField("Header search: hours before the date", s.SearchHoursBefore, 0, 240, v => s.SearchHoursBefore = v);
        NumberField("Header search: hours after the date", s.SearchHoursAfter, 0, 240, v => s.SearchHoursAfter = v);
        NumberField("Then look further back (days)", s.SearchDaysBack, 0, 60, v => s.SearchDaysBack = v);
        NumberField("Accept missing articles (%)", s.MaxMissingPercent, 0, 100, v => s.MaxMissingPercent = v);
        NumberField("Accept missing files", s.MaxMissingFiles, 0, 100, v => s.MaxMissingFiles = v);
        Note("The header search runs when the search engines find nothing good enough. Its servers are chosen in the Manager tab.");

        Page("DynaSearch");
        NumberField("Check every (minutes)", s.WatchMinutes, 15, 10000, v => s.WatchMinutes = v);
        Check("Also ask NZBIndex and Binsearch", s.WatchFreeSites, v => s.WatchFreeSites = v);
        Note("These free sites ask automated programs to hold back. If you allow them, use few searches and long intervals. Newznab indexers are always asked. They often limit the searches per day: every DynaSearch counts at every check.");

        Page("Newsgroups");
        NumberField("Headers at the first update of a group", (int)s.FirstHeaders, 1000, 50_000_000, v => s.FirstHeaders = v);
        NumberField("Delete headers older than (days, 0 = keep)", s.KeepHeaderDays, 0, 10000, v => s.KeepHeaderDays = v);
        NumberField("Ask before reading more than (million headers)", s.AskAboveMillion, 1, 10000, v => s.AskAboveMillion = v);
        Check("Leave out hidden posts (random names, no file information)", s.SkipObfuscated, v => s.SkipObfuscated = v);
        Note("Without the check mark hidden posts are stored too, which makes large groups much bigger. It applies to headers read from now on. For headers already read: delete all headers of the group and get them again.");

        Page("Display");
        Check("Table view: alternating light and dark rows in all lists", s.TableView, v => s.TableView = v);
        Check("Group the bots at the bottom by server", s.GroupBots, v => s.GroupBots = v);
        Note("One row per server with the total speed and the number of working bots. Click the arrow to see its bots. Without the check mark all bots are in one list.");
        Check("Closing the window keeps the program running in the tray", s.CloseToTray, v => s.CloseToTray = v);
        Note("Downloads and DynaSearch go on. The tray icon is always there while the program runs: click it to open the window, right-click it and choose Close to end the program.");

        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 44, Padding = new Padding(8, 6, 8, 6) };
        bar.Controls.AddRange([cancel, ok]);
        Controls.AddRange([_pages, _topics, bar]);
        AcceptButton = ok; CancelButton = cancel;

        _topics.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            bool on = (e.State & DrawItemState.Selected) != 0; // SelectedIndex can still be the old one here
            using var back = new SolidBrush(on ? SystemColors.Window : _topics.BackColor);
            e.Graphics.FillRectangle(back, e.Bounds);
            if (on) { using var mark = new SolidBrush(Color.FromArgb(0, 120, 212)); e.Graphics.FillRectangle(mark, e.Bounds.X, e.Bounds.Y, 4, e.Bounds.Height); }
            TextRenderer.DrawText(e.Graphics, _topics.Items[e.Index].ToString(), Font, Rectangle.Inflate(e.Bounds, -12, 0), Color.Black, TextFormatFlags.VerticalCenter);
        };
        _topics.SelectedIndexChanged += (_, _) => { _topics.Invalidate(); for (int i = 0; i < _pageList.Count; i++) _pageList[i].Visible = i == _topics.SelectedIndex; };
        _topics.SelectedIndex = 0;

        FormClosing += (_, e) =>
        {
            if (DialogResult != DialogResult.OK) return;
            if (!Usable(folder, "Download folder", 0) || (watch.Text.Trim().Length > 0 && !Usable(watch, "NZB folder", 1))) { e.Cancel = true; return; }
            _apply.ForEach(a => a());
            s.Save();
        };
    }

    private bool Usable(TextBox box, string name, int page)
    {
        try
        {
            if (!Path.IsPathFullyQualified(box.Text.Trim())) throw new IOException("please enter a full path such as D:\\Downloads");
            Directory.CreateDirectory(box.Text.Trim());
            return true;
        }
        catch (Exception x) { _topics.SelectedIndex = page; MessageBox.Show(this, $"{name}: {x.Message}", Text); return false; }
    }

    private void Page(string title)
    {
        _page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true, Visible = false };
        _page.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _pages.Controls.Add(_page);
        _pageList.Add(_page);
        _topics.Items.Add(title);
    }

    private void Wide(Control c) { c.Margin = new Padding(3, 5, 3, 5); _page.Controls.Add(c); _page.SetColumnSpan(c, 2); }
    private void Note(string text) => Wide(new Label { Text = text, AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(500, 0) });
    private void Label(string text) => _page.Controls.Add(new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 5, 12, 5) });

    private void Check(string text, bool value, Action<bool> set)
    {
        var c = new CheckBox { Text = text, Checked = value, AutoSize = true };
        Wide(c);
        _apply.Add(() => set(c.Checked));
    }

    private void NumberField(string text, int value, int min, int max, Action<int> set)
    {
        Label(text);
        var n = new NumericUpDown { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Width = 90 };
        _page.Controls.Add(n);
        _apply.Add(() => set((int)n.Value));
    }

    private TextBox PathField(string text, string value, Action<string> set)
    {
        Label(text);
        var row = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var box = new TextBox { Text = value, Anchor = AnchorStyles.Left | AnchorStyles.Right };
        var pick = new Button { Text = "...", Width = 34 };
        pick.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { InitialDirectory = box.Text };
            if (d.ShowDialog(this) == DialogResult.OK) box.Text = d.SelectedPath;
        };
        row.Controls.Add(box); row.Controls.Add(pick);
        _page.Controls.Add(row);
        _apply.Add(() => set(box.Text.Trim()));
        return box;
    }

    private static void Associate()
    {
        using var c = Registry.CurrentUser.CreateSubKey(@"Software\Classes\nzbleecher.nzb\shell\open\command");
        c.SetValue("", $"\"{Environment.ProcessPath}\" \"%1\"");
        using var i = Registry.CurrentUser.CreateSubKey(@"Software\Classes\nzbleecher.nzb\DefaultIcon");
        i.SetValue("", $"\"{Environment.ProcessPath}\",0");
        using var x = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.nzb");
        x.SetValue("", "nzbleecher.nzb");
    }
}
