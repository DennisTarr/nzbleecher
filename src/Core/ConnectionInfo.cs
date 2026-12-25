namespace NzbLeecher.Core;

/// <summary>What one connection is doing, for display.</summary>
public sealed class ConnectionInfo(string server, int number, int level)
{
    private double _lastSpeed;
    private long _started, _bytes;
    internal NntpConnection? Link;
    public string Server { get; } = server;
    public int Number { get; } = number;
    /// <summary>0 = main server, higher = backup server that is only asked for missing articles.</summary>
    public int Level { get; } = level;
    public string Action { get; internal set; } = "";
    public string Description { get; internal set; } = "";
    public bool Busy { get; private set; }
    public bool Error { get; internal set; }
    public long Expected { get; private set; }
    public double Progress => Busy && Expected > 0 && Link is { } l ? Math.Min(1, (double)l.Received / Expected) : 0;
    public double Speed
    {
        get
        {
            long ms = Environment.TickCount64 - _started;
            return !Busy ? 0 : ms > 300 && Link is { } l ? l.Received * 1000.0 / ms : _lastSpeed;
        }
    }

    internal void Begin(NzbJob job, NzbFile file, Segment segment)
    {
        Action = $"Leeching file part ( {segment.Number} / {file.Segments.Length} )";
        Description = $"{job.Name} | {file.Name}";
        Expected = segment.Bytes;
        _started = Environment.TickCount64;
        Error = false;
        Busy = true;
    }

    internal void End()
    {
        long ms = Environment.TickCount64 - _started;
        if (Link is not { } l) return;
        Interlocked.Add(ref _bytes, l.Received);
        if (ms > 0) _lastSpeed = l.Received * 1000.0 / ms;
    }

    /// <summary>Bytes received since the last call, for the traffic counter.</summary>
    public long TakeBytes() => Interlocked.Exchange(ref _bytes, 0);

    internal void Rest(string action, bool error = false) { Busy = false; Description = ""; Action = action; Error = error; }
}
