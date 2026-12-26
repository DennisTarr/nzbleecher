using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>The connections (bots) at the bottom: one row per server that opens to its bots, or a flat list.</summary>
public sealed partial class MainForm
{
    private readonly FastList _connections = new(("#", 32, true), ("Server", 170, false), ("Bot action", 250, false), ("Progress", 80, false), ("Description", 460, false), ("Speed", 80, true));
    /// <summary>Bot is null in the row of a server.</summary>
    private List<(int Level, ConnectionInfo? Bot)> _botRows = [];
    private readonly Queue<(long Time, long[] Bytes)> _serverSamples = new();
    private double[] _serverRates = [];
    private static readonly Color ServerRow = Color.FromArgb(222, 233, 247);

    private void BuildBots()
    {
        _connections.GetCell = (r, c) => r >= _botRows.Count ? new Cell("") : _botRows[r].Bot is { } bot ? BotCell(bot, c) : BotServerCell(_botRows[r].Level, c);
        _connections.RowColor = r => r < _botRows.Count && _botRows[r].Bot is null ? ServerRow : null;
        _connections.RowPress += row => { if (OnArrow) ToggleBots(row); };
        _connections.RowDoubleClick += () => { if (_connections.SelectedIndices.Count > 0) ToggleBots(_connections.SelectedIndices[0]); }; // two quick clicks on the arrow open and close
        _connections.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Left or Keys.Right or Keys.Enter) || _connections.SelectedIndices.Count == 0) return;
            int row = _connections.SelectedIndices[0];
            if (row >= _botRows.Count || _botRows[row].Bot is not null) return;
            e.Handled = true;
            if (e.KeyCode == Keys.Enter || (e.KeyCode == Keys.Right) != _settings.OpenBotServers.Contains(BotHost(_botRows[row].Level))) ToggleBots(row);
        };
    }

    /// <summary>The arrow opens with one click, the rest of the row with a double click.</summary>
    private bool OnArrow => _connections.LastClick.X < _connections.Columns[0].Width + LogicalToDeviceUnits(18);

    private string BotHost(int level) => _engine.Connections.FirstOrDefault(c => c.Level == level)?.Server ?? "";

    private void ToggleBots(int row)
    {
        if (row < 0 || row >= _botRows.Count || _botRows[row].Bot is not null) return;
        string host = BotHost(_botRows[row].Level);
        if (!_settings.OpenBotServers.Remove(host)) _settings.OpenBotServers.Add(host);
        ShowBots();
    }

    private void TickBots()
    {
        // like the total speed, over the last three seconds
        var bytes = _engine.ServerMeters.Select(m => m.TotalBytes).ToArray();
        if (_serverSamples.Count > 0 && (_serverSamples.Last().Bytes is var last && (last.Length != bytes.Length || last.Zip(bytes).Any(b => b.First > b.Second)))) _serverSamples.Clear(); // new session
        long now = Environment.TickCount64;
        _serverSamples.Enqueue((now, bytes));
        while (_serverSamples.Count > 7) _serverSamples.Dequeue();
        var first = _serverSamples.Peek();
        _serverRates = bytes.Select((b, i) => now > first.Time ? (b - first.Bytes[i]) * 1000.0 / (now - first.Time) : 0).ToArray();
        ShowBots();
    }

    private void ShowBots()
    {
        var rows = new List<(int Level, ConnectionInfo? Bot)>();
        foreach (var server in _engine.Connections.GroupBy(c => c.Level))
        {
            if (_settings.GroupBots) rows.Add((server.Key, null));
            if (!_settings.GroupBots || _settings.OpenBotServers.Contains(server.First().Server)) rows.AddRange(server.Select(c => (c.Level, (ConnectionInfo?)c)));
        }
        if (rows.Count == _botRows.Count) { _botRows = rows; _connections.SetCount(rows.Count); return; } // the usual case, twice a second
        _connections.KeepPlace(r => r < _botRows.Count ? (_botRows[r].Level, _botRows[r].Bot?.Number ?? 0) : (-1, r), () =>
        {
            _botRows = rows;
            _connections.SelectedIndices.Clear();
            _connections.SetCount(rows.Count);
        });
    }

    private Cell BotCell(ConnectionInfo x, int column)
    {
        Color? color = x.Error ? Color.Firebrick : x.Busy ? null : Color.Gray;
        return column switch
        {
            0 => new Cell($"{x.Number}", Color: color), 1 => new Cell((_settings.GroupBots ? "        " : "") + x.Server, Color: color), 2 => new Cell(x.Action, Color: color),
            3 => x.Busy ? new Cell("", x.Progress) : new Cell(""), 4 => new Cell(x.Description), _ => new Cell(x.Busy ? $"{x.Speed / 1024:N0} KB/s" : ""),
        };
    }

    /// <summary>All bots of a server together. The bar shows how many of them are working.</summary>
    private Cell BotServerCell(int level, int column)
    {
        var bots = _engine.Connections.Where(c => c.Level == level).ToList();
        if (bots.Count == 0) return new Cell("");
        int busy = bots.Count(b => b.Busy);
        var failed = bots.Where(b => b.Error).ToList();
        Color? color = busy > 0 ? null : failed.Count > 0 ? Color.Firebrick : Color.Gray;
        return column switch
        {
            1 => new Cell($"{(_settings.OpenBotServers.Contains(bots[0].Server) ? "\u25BE" : "\u25B8")} {bots[0].Server}"),
            2 => new Cell(busy > 0 ? $"Leeching with {busy} of {bots.Count} bots" : failed.Count > 0 ? failed[0].Action : bots.GroupBy(b => b.Action).MaxBy(g => g.Count())!.Key, Color: color),
            3 => new Cell($"{busy} / {bots.Count}", (double)busy / bots.Count),
            4 when failed.Count > 0 => new Cell($"{failed.Count} of {bots.Count} bots: {failed[0].Action}", Color: Color.Firebrick),
            4 => new Cell(string.Join(", ", bots.Where(b => b.Busy).Select(b => b.Description.Split(" | ")[0]).Distinct())),
            5 => new Cell(level < _serverRates.Length && _serverRates[level] >= 1024 ? $"{_serverRates[level] / 1024:N0} KB/s" : ""),
            _ => new Cell(""),
        };
    }
}
