namespace NzbLeecher.App;

/// <summary>Shows a text message.</summary>
public sealed class ReaderForm : Form
{
    public ReaderForm(string subject, string from, string date, string text)
    {
        Text = subject; ClientSize = new Size(820, 620); StartPosition = FormStartPosition.CenterParent; Font = new Font("Segoe UI", 9f); KeyPreview = true;
        var body = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window, Font = new Font("Consolas", 10f), Text = text, DetectUrls = false };
        var head = new Label { Dock = DockStyle.Top, AutoSize = false, Height = 66, Padding = new Padding(8, 6, 8, 6), BackColor = Color.FromArgb(240, 240, 240), Text = $"{subject}\n{from}\n{date}", UseMnemonic = false };
        Controls.AddRange([body, head]);
        body.BringToFront();
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }
}
