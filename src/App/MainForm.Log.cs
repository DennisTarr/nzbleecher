using System.Diagnostics;
using System.Globalization;

namespace NzbLeecher.App;

/// <summary>Log tab. Every line also goes to log.txt in the data folder, so it survives a restart.</summary>
public sealed partial class MainForm
{
    private const int LogLines = 5000;
    private const string LogTime = "yyyy-MM-dd HH:mm:ss";
    private readonly FastList _log = new(("Time", 140, false), ("Message", 1300, false));
    private readonly List<(DateTime Time, string Text)> _logRows = [];
    private readonly Dictionary<string, string> _serverErrors = [];
    private static string LogFile => Path.Combine(AppSettings.Folder, "log.txt");

    private void BuildLogTab()
    {
        AddTab("Log", _log, Bar(
            Tool("Copy", '\uE8C8', Blue, "Copy the selected lines, or all (Ctrl+C)", CopyLog, true),
            Tool("Open file", '\uE8E5', Dark, "Open the log file", () => { if (File.Exists(LogFile)) Process.Start(new ProcessStartInfo(LogFile) { UseShellExecute = true }); }, true),
            Tool("Clear", '\uEA99', Orange, "Delete the log", ClearLog, true)));
        _log.GetCell = (r, c) => r >= _logRows.Count ? new Cell("") : c == 0 ? new Cell($"{_logRows[r].Time:dd.MM.yyyy HH:mm:ss}", Color: Color.Gray) : new Cell(_logRows[r].Text);
        _log.KeyDown += (_, e) => { if (e.KeyData == (Keys.Control | Keys.C)) CopyLog(); };
        LoadLog();
        AddLog($"nzbleecher {Application.ProductVersion.Split('+')[0]} started");
    }

    private void LoadLog()
    {
        try
        {
            if (!File.Exists(LogFile)) return;
            var lines = File.ReadAllLines(LogFile);
            foreach (string l in lines.TakeLast(LogLines / 2))
                if (l.Length > LogTime.Length + 1 && DateTime.TryParseExact(l[..LogTime.Length], LogTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) _logRows.Add((t, l[(LogTime.Length + 2)..]));
            if (lines.Length > LogLines) File.WriteAllLines(LogFile, lines.TakeLast(LogLines / 2)); // keeps the file small
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void AddLog(string text)
    {
        var now = DateTime.Now;
        text = text.ReplaceLineEndings(" ");
        bool atEnd = _logRows.Count == 0 || !_log.IsHandleCreated || !_log.Visible || _log.ClientRectangle.IntersectsWith(_log.GetItemRect(_logRows.Count - 1));
        _logRows.Add((now, text));
        if (_logRows.Count > LogLines) _logRows.RemoveRange(0, LogLines / 10);
        _log.SetCount(_logRows.Count);
        if (atEnd && _log.IsHandleCreated) _log.EnsureVisible(_logRows.Count - 1); // do not pull the user away from older lines
        try { File.AppendAllText(LogFile, $"{now.ToString(LogTime, CultureInfo.InvariantCulture)}  {text}{Environment.NewLine}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void CopyLog()
    {
        var rows = _log.SelectedIndices.Count > 0 ? _log.SelectedIndices.Cast<int>().Where(i => i < _logRows.Count).Select(i => _logRows[i]) : _logRows;
        Copy(string.Join(Environment.NewLine, rows.Select(r => $"{r.Time:dd.MM.yyyy HH:mm:ss}  {r.Text}")));
    }

    private void ClearLog()
    {
        if (MessageBox.Show(this, "Delete the log?", Text, MessageBoxButtons.OKCancel) == DialogResult.OK) DeleteLog();
    }

    private void DeleteLog()
    {
        _logRows.Clear();
        _log.SelectedIndices.Clear();
        _log.SetCount(0);
        try
        {
            if (!File.Exists(LogFile)) return;
            using (var f = new FileStream(LogFile, FileMode.Open, FileAccess.Write))
            {   // overwritten first, so that recovery tools find less (an SSD can still keep old copies)
                var zeros = new byte[65536];
                for (long left = f.Length; left > 0; left -= zeros.Length) f.Write(zeros, 0, (int)Math.Min(left, zeros.Length));
                f.Flush(true);
            }
            File.Delete(LogFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AddLog("The log file could not be deleted: " + e.Message); }
    }

    /// <summary>Logs when a server starts to fail, fails differently, or works again.</summary>
    private void TickServerErrors()
    {
        foreach (var server in _engine.Connections.GroupBy(c => c.Server))
        {
            string error = server.Any(c => c.Busy && !c.Error) ? "" : server.FirstOrDefault(c => c.Error)?.Action ?? "";
            string before = _serverErrors.GetValueOrDefault(server.Key, "");
            if (error == before || (error.Length == 0 && !server.Any(c => c.Busy))) continue;
            _serverErrors[server.Key] = error;
            Log(error.Length > 0 ? $"{server.Key}: {error}" : $"{server.Key}: working again");
        }
    }
}
