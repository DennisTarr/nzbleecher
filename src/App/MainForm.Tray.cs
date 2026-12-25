using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>Tray icon, there as long as the program runs, and what is remembered of the window.</summary>
public sealed partial class MainForm
{
    private readonly NotifyIcon _tray = new();
    private bool _exit, _asking;

    private void BuildTray()
    {
        _tray.Icon = new Icon(Icon!, SystemInformation.SmallIconSize);
        var pause = new ToolStripMenuItem("Pause", null, (_, _) => { _engine.Paused = !_engine.Paused; _resumeAt = null; _lowSpace = false; Log(_engine.Paused ? "Downloads paused" : "Downloads resumed"); });
        var menu = new ContextMenuStrip();
        menu.Items.AddRange([new ToolStripMenuItem("Open", null, (_, _) => ShowWindow()) { Font = new Font(menu.Font, FontStyle.Bold) }, pause, new ToolStripSeparator(), new ToolStripMenuItem("Close", null, (_, _) => Quit())]);
        menu.Opening += (_, _) => pause.Text = _engine.Paused ? "Resume" : "Pause";
        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
        _tray.Text = Title;
        _tray.Visible = true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetLastActivePopup(IntPtr window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);

    private void HideToTray()
    {
        KeepLayout();
        _settings.Save();
        Hide();
    }

    private void ShowWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        if (IsWindowEnabled(Handle)) Activate(); else SetForegroundWindow(GetLastActivePopup(Handle)); // a dialog is open
        Tick();
    }

    /// <summary>Close from the tray menu: really ends the program.</summary>
    private void Quit()
    {
        if (_asking || _closing) return;
        if (!IsWindowEnabled(Handle)) { ShowWindow(); return; } // an open dialog must be answered first
        var busy = _engine.Jobs.Where(j => (!j.DownloadFinished && !j.Paused && !_engine.Paused) || j.Stage is JobStage.Checking or JobStage.Repairing or JobStage.Unpacking).ToList();
        if (busy.Count > 0)
        {
            _asking = true;
            try
            {
                if (MessageBox.Show($"{(busy.Count == 1 ? "1 download is" : $"{busy.Count} downloads are")} still active. Close anyway?\n\nThey continue at the next start.", "nzbleecher", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            }
            finally { _asking = false; }
        }
        _exit = true;
        Close();
    }

    private void TrayText()
    {
        int left = _engine.Jobs.Count(j => !j.DownloadFinished);
        string text = Title + (_engine.Paused ? "\nPaused" : left > 0 ? $"\n{left} download{(left == 1 ? "" : "s")}, {Format.Speed(_rate)}" : "\nIdle");
        if (_tray.Text != text) _tray.Text = text;
    }

    private void RestoreWindow()
    {
        if (_settings.WindowBounds is [var x, var y, var w, var h])
        {
            var bounds = new Rectangle(x, y, w, h);
            // the title bar must be reachable: a monitor can be gone since the last time
            if (Screen.AllScreens.Any(s => Rectangle.Intersect(s.WorkingArea, bounds with { Height = 30 }) is { Width: > 100, Height: > 10 })) { StartPosition = FormStartPosition.Manual; Bounds = bounds; }
        }
        if (_settings.WindowMaximized) WindowState = FormWindowState.Maximized;
    }

    private void KeepLayout()
    {
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _settings.WindowBounds = [b.X, b.Y, b.Width, b.Height];
        if (WindowState != FormWindowState.Minimized) _settings.WindowMaximized = WindowState == FormWindowState.Maximized;
        _settings.BottomHeight = _bottom.Height;
        _settings.GraphWidth = _graph.Width;
    }
}
