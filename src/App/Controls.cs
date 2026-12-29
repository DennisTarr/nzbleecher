using System.Drawing.Drawing2D;

namespace NzbLeecher.App;

public sealed record Cell(string Text, double? Bar = null, Color? Color = null, double Bad = 0);

/// <summary>Dense virtual list with progress bars.</summary>
public sealed class FastList : ListView
{
    public Func<int, int, Cell>? GetCell;
    public Func<int, Color?>? RowColor;
    /// <summary>Alternating light and dark rows and column lines, for all lists.</summary>
    public static bool TableView { get; set; }
    /// <summary>Column widths of all lists, saved in the settings. A list is identified by its column titles.</summary>
    public static Dictionary<string, int[]> Widths { get; set; } = [];
    private readonly string? _key;
    /// <summary>The row whose content is shown elsewhere. It stays highlighted when nothing is selected in this list.</summary>
    public Func<int, bool>? Current;

    /// <summary>Space and Enter on selected rows. A key that is held down repeats itself, but acts only once.</summary>
    public void OnKeys(Action space, Action enter)
    {
        bool held = false;
        KeyDown += (_, e) =>
        {
            if (e.KeyData is not (Keys.Space or Keys.Enter)) return;
            e.Handled = e.SuppressKeyPress = true;
            if (held) return;
            held = true;
            if (e.KeyData == Keys.Space) space(); else enter();
        };
        KeyUp += (_, e) => { if (e.KeyCode is Keys.Space or Keys.Enter) held = false; };
        LostFocus += (_, _) => held = false;
    }

    public FastList(params (string Title, int Width, bool Right)[] columns)
    {
        View = View.Details; FullRowSelect = true; VirtualMode = true; OwnerDraw = true; HideSelection = false;
        DoubleBuffered = true; Dock = DockStyle.Fill; BorderStyle = BorderStyle.None;
        string key = string.Join('|', columns.Select(c => c.Title));
        var saved = Widths.TryGetValue(key, out var widths) && widths.Length == columns.Length ? widths : null;
        for (int i = 0; i < columns.Length; i++) Columns.Add(columns[i].Title, saved is null ? columns[i].Width : Math.Clamp(saved[i], 15, 4000), columns[i].Right ? HorizontalAlignment.Right : HorizontalAlignment.Left);
        _key = key;
        RetrieveVirtualItem += (_, e) =>
        {
            var item = new ListViewItem(GetCell?.Invoke(e.ItemIndex, 0).Text ?? "");
            for (int i = 1; i < Columns.Count; i++) item.SubItems.Add("");
            e.Item = item;
        };
        DrawColumnHeader += (_, e) => e.DrawDefault = true;
        DrawSubItem += PaintCell;
    }

    /// <summary>Double click on a row. The event of the base class depends on the release of the button and gets lost in virtual lists.</summary>
    public event Action? RowDoubleClick;

    /// <summary>Where the last left click was. Mouse events of a list have the present place of the pointer instead.</summary>
    public Point LastClick { get; private set; }
    /// <summary>Left button pressed on a row.</summary>
    public event Action<int>? RowPress;

    protected override void OnColumnWidthChanged(ColumnWidthChangedEventArgs e)
    {
        base.OnColumnWidthChanged(e);
        if (_key is not null && IsHandleCreated) Widths[_key] = Columns.Cast<ColumnHeader>().Select(c => c.Width).ToArray();
    }

    protected override void WndProc(ref Message m)
    {
        int at = m.Msg is 0x201 or 0x203 ? (int)m.LParam : 0;
        if (m.Msg is 0x201 or 0x203) LastClick = new((short)at, (short)(at >> 16));
        base.WndProc(ref m);
        if (m.Msg is not (0x201 or 0x203) || HitTest((short)at, (short)(at >> 16)).Item is not { } item) return; // WM_LBUTTONDOWN, WM_LBUTTONDBLCLK
        int row = item.Index;
        if (m.Msg == 0x201) { if (RowPress is not null) BeginInvoke(() => RowPress(row)); }
        else BeginInvoke(() => RowDoubleClick?.Invoke());
    }

    public void SetCount(int n)
    {
        if (VirtualListSize != n) VirtualListSize = n;
        Invalidate();
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        if (Current is not null) Invalidate();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr w, IntPtr l);

    /// <summary>Sorts or fills the list anew. Selected rows stay selected, and the focused one keeps its place in the window.</summary>
    /// <param name="key">Identifies the content of a row, before and after.</param>
    public void KeepPlace<T>(Func<int, T> key, Action refill) where T : notnull
    {
        int first = SelectedIndices.Count == 0 || !IsHandleCreated ? -1 : SelectedIndices[0];
        if (first < 0) { refill(); return; }
        int focused = (int)SendMessageW(Handle, 0x100C, -1, 1); // LVM_GETNEXTITEM, LVNI_FOCUSED
        if (focused < 0 || !SelectedIndices.Contains(focused)) focused = first;
        // thousands of selected rows would take long to select again
        var wanted = SelectedIndices.Count > 2000 ? [key(focused)] : SelectedIndices.Cast<int>().Select(key).ToHashSet();
        var anchor = key(focused);
        int line = focused - (int)SendMessageW(Handle, 0x1027, 0, 0), page = (int)SendMessageW(Handle, 0x1028, 0, 0); // LVM_GETTOPINDEX, LVM_GETCOUNTPERPAGE

        BeginUpdate();
        try
        {
            refill();
            int now = -1;
            for (int i = 0; i < VirtualListSize; i++)
            {
                var k = key(i);
                if (!wanted.Contains(k)) continue;
                SelectedIndices.Add(i);
                if (now < 0 && k.Equals(anchor)) now = i;
            }
            if (now < 0) return;
            Items[now].Focused = true;
            if (line < 0 || line >= page) return; // it was scrolled out of the window
            int move = now - line - (int)SendMessageW(Handle, 0x1027, 0, 0);
            if (move != 0) SendMessageW(Handle, 0x1014, 0, move * GetItemRect(now).Height); // LVM_SCROLL
        }
        finally { EndUpdate(); }
    }

    private void PaintCell(object? sender, DrawListViewSubItemEventArgs e)
    {
        var cell = GetCell?.Invoke(e.ItemIndex, e.ColumnIndex) ?? new Cell("");
        bool selected = SelectedIndices.Contains(e.ItemIndex) || (Current?.Invoke(e.ItemIndex) == true && SelectedIndices.Count == 0);
        var rowColor = RowColor?.Invoke(e.ItemIndex) ?? BackColor;
        if (TableView && e.ItemIndex % 2 == 1) rowColor = Color.FromArgb(rowColor.R * 232 / 255, rowColor.G * 239 / 255, rowColor.B * 247 / 255);
        using (var back = new SolidBrush(selected ? SystemColors.Highlight : rowColor)) e.Graphics.FillRectangle(back, e.Bounds);
        if (TableView && !selected) { using var line = new Pen(Color.FromArgb(208, 216, 226)); e.Graphics.DrawLine(line, e.Bounds.Right - 1, e.Bounds.Top, e.Bounds.Right - 1, e.Bounds.Bottom); }
        var text = selected ? SystemColors.HighlightText : cell.Color ?? ForeColor;
        if (cell.Bar is { } value)
        {
            var r = Rectangle.Inflate(e.Bounds, -1, -1);
            using var empty = new SolidBrush(Color.FromArgb(246, 249, 253));
            e.Graphics.FillRectangle(empty, r);
            var fill = r with { Width = (int)(r.Width * Math.Clamp(value, 0, 1)) };
            if (fill.Width > 0)
            {
                using var b = new SolidBrush(Color.FromArgb(160, 192, 230));
                e.Graphics.FillRectangle(b, fill);
            }
            if (cell.Bad > 0)
            {   // missing articles, right of what arrived
                using var red = new SolidBrush(Color.FromArgb(240, 160, 150));
                e.Graphics.FillRectangle(red, r with { X = r.X + fill.Width, Width = Math.Min(r.Width - fill.Width, Math.Max(2, (int)(r.Width * cell.Bad))) });
            }
            TextRenderer.DrawText(e.Graphics, cell.Text, Font, e.Bounds, Color.Black, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            return;
        }
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix
            | (Columns[e.ColumnIndex].TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left);
        TextRenderer.DrawText(e.Graphics, cell.Text, Font, Rectangle.Inflate(e.Bounds, -3, 0), text, flags);
    }
}

/// <summary>Speed over the last minutes, one value a second. A wider graph shows a longer time.</summary>
public sealed class SpeedGraph : Control
{
    private readonly Queue<double> _values = new();
    private Bitmap? _mark;
    public SpeedGraph() { DoubleBuffered = true; ResizeRedraw = true; BackColor = Color.FromArgb(172, 222, 172); }

    /// <summary>The program icon in shades of the background: white becomes a little lighter, blue a little darker.</summary>
    private void DrawMark(Graphics g)
    {
        int size = Math.Min(Width, Height) * 7 / 10;
        if (size < 24) return;
        if (_mark?.Width != size)
        {
            _mark?.Dispose();
            _mark = new Bitmap(size, size);
            using var stream = typeof(SpeedGraph).Assembly.GetManifestResourceStream("nzbleecher.ico")!;
            using var icon = new Icon(stream, 256, 256);
            using var image = icon.ToBitmap();
            const float strength = 0.24f, middle = 0.62f; // of the brightness, this one keeps the background colour
            float[] Row(float part) => [part * strength, part * strength, part * strength, 0, 0];
            using var colors = new System.Drawing.Imaging.ImageAttributes();
            colors.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix([Row(0.30f), Row(0.59f), Row(0.11f), [0, 0, 0, 1, 0],
                [BackColor.R / 255f - middle * strength, BackColor.G / 255f - middle * strength, BackColor.B / 255f - middle * strength, 0, 1]]));
            using var m = Graphics.FromImage(_mark);
            m.InterpolationMode = InterpolationMode.HighQualityBicubic;
            m.PixelOffsetMode = PixelOffsetMode.HighQuality;
            m.DrawImage(image, new Rectangle(0, 0, size, size), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, colors);
        }
        int edge = LogicalToDeviceUnits(6);
        g.DrawImage(_mark, new Rectangle(Width - size - edge, Height - size - edge, size, size));
    }

    protected override void Dispose(bool disposing) { if (disposing) _mark?.Dispose(); base.Dispose(disposing); }

    public void Add(double bytesPerSecond)
    {
        _values.Enqueue(bytesPerSecond);
        while (_values.Count > 5000) _values.Dequeue();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        DrawMark(g);
        using var grid = new Pen(Color.FromArgb(120, 165, 125));
        for (int i = 1; i < 4; i++) g.DrawLine(grid, Width * i / 4, 0, Width * i / 4, Height);
        if (_values.Count == 0) return;
        float step = LogicalToDeviceUnits(100) / 120f;
        var shown = _values.TakeLast((int)(Width / step) + 2).ToList();
        double max = Math.Max(shown.Max() * 1.1, 1 << 20);
        var points = shown.Select((v, i) => new PointF(Width - (shown.Count - 1 - i) * step, (float)(Height - 1 - v / max * (Height - 4)))).ToList();
        if (points.Count > 1)
        {
            using var fill = new SolidBrush(Color.FromArgb(120, 84, 150, 96));
            g.FillPolygon(fill, [new PointF(points[0].X, Height), .. points, new PointF(points[^1].X, Height)]);
            using var line = new Pen(Color.FromArgb(52, 112, 66), 1.5f);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawLines(line, points.ToArray());
        }
        TextRenderer.DrawText(g, Format.Speed(_values.Last()), Font, new Point(4, 3), Color.FromArgb(30, 70, 40));
    }
}

/// <summary>Flat tabs with a coloured line on the active one.</summary>
public sealed class TabStrip : Control
{
    public List<string> Titles { get; } = [];
    public int Active { get; private set; } = -1;
    public event Action<int>? Changed;
    public TabStrip() { DoubleBuffered = true; Height = 32; Dock = DockStyle.Top; }
    private int TabWidth => Math.Min(LogicalToDeviceUnits(215), Width / Math.Max(1, Titles.Count));
    public void SetTitle(int i, string text) { if (Titles[i] != text) { Titles[i] = text; Invalidate(); } }
    public void Activate(int i) { if (i == Active) return; Active = i; Invalidate(); Changed?.Invoke(i); }
    protected override void OnMouseDown(MouseEventArgs e) { int i = e.X / Math.Max(1, TabWidth); if (i < Titles.Count) Activate(i); }

    protected override void OnPaint(PaintEventArgs e)
    {
        for (int i = 0; i < Titles.Count; i++)
        {
            var r = new Rectangle(i * TabWidth, 0, TabWidth, Height);
            using var back = new SolidBrush(i == Active ? Color.FromArgb(240, 240, 240) : Color.FromArgb(203, 203, 203));
            e.Graphics.FillRectangle(back, r);
            if (i == Active) { using var line = new SolidBrush(Color.FromArgb(0, 120, 212)); e.Graphics.FillRectangle(line, r.X, 0, r.Width, 4); }
            else { using var edge = new Pen(Color.FromArgb(160, 160, 160)); e.Graphics.DrawLine(edge, r.Right - 1, 0, r.Right - 1, Height); }
            TextRenderer.DrawText(e.Graphics, Titles[i], Font, Rectangle.Inflate(r, -8, 0), Color.FromArgb(30, 30, 30), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}

/// <summary>Flat toolbar button with a symbol from the Windows icon font. Tall buttons have the symbol on top.</summary>
public sealed class ToolButton : Control
{
    private static readonly string IconFont = FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
    private readonly Font _icon;
    private readonly Color _color;
    private readonly bool _tall;
    private string _symbol;
    private bool _hover;

    public ToolButton(string text, char symbol, Color color, bool tall)
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        _symbol = symbol.ToString(); _color = color; _tall = tall; _icon = new Font(IconFont, tall ? 18f : 13f);
        Text = text; Margin = new Padding(1); Size = tall ? new Size(78, 66) : new Size(88, 33);
    }

    /// <summary>Accepts the standard BM_CLICK message, so UI tests can press it even when the window is covered.</summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0xF5) { if (Enabled) OnClick(EventArgs.Empty); return; }
        base.WndProc(ref m);
    }

    public void Set(string text, char symbol) { if (Text == text) return; Text = text; _symbol = symbol.ToString(); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_hover && Enabled) { using var b = new SolidBrush(Color.FromArgb(218, 232, 246)); e.Graphics.FillRectangle(b, ClientRectangle); }
        const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        var icon = Enabled ? _color : Color.FromArgb(178, 178, 178);
        var text = Enabled ? Color.Black : Color.Gray;
        if (_tall)
        {
            TextRenderer.DrawText(e.Graphics, _symbol, _icon, new Rectangle(0, 2, Width, Height * 6 / 10), icon, center);
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(0, Height * 6 / 10, Width, Height * 4 / 10), text, center);
        }
        else
        {
            TextRenderer.DrawText(e.Graphics, _symbol, _icon, new Rectangle(2, 0, Height, Height), icon, center);
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(Height + 4, 0, Width - Height - 4, Height), text, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }
    }
    protected override void Dispose(bool disposing) { if (disposing) _icon.Dispose(); base.Dispose(disposing); }
}

public static class Format
{
    public static string Kb(long b) => $"{b / 1024:N0} KB";
    public static string Remaining(double seconds) => !double.IsFinite(seconds) || seconds >= 360_000 ? "" : seconds >= 3600 ? $"~{(int)seconds / 3600}h:{(int)seconds / 60 % 60:00}m" : $"~{(int)seconds / 60:00}m:{(int)seconds % 60:00}s";
    public static string Size(double b) => b >= 1L << 30 ? $"{b / (1L << 30):0.00} GB" : b >= 1 << 20 ? $"{b / (1 << 20):0.0} MB" : $"{b / 1024:0} KB";
    public static string Speed(double b) => $"{b / (1 << 20):0.0} MB/s";
    public static string Time(double seconds) => double.IsFinite(seconds) && seconds < 360_000 ? TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "-";
}
