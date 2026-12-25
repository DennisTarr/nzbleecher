namespace NzbLeecher.Core;

public enum SegmentState : byte { Pending = 0, Leased = 1, Done = 2, Missing = 3 }

public sealed class Segment(int number, long bytes, string messageId)
{
    public int Number { get; } = number;
    public long Bytes { get; } = bytes;
    public string MessageId { get; } = messageId;
    public SegmentState State;
    public int Failures;
    /// <summary>Index of the server to ask. Rises when a server does not have the article.</summary>
    public int Level;
    /// <summary>Decoded position in the file, known once the article has been written.</summary>
    public long Offset;
    public int Length;
}

public sealed class NzbFile
{
    public required int Index { get; init; }
    public required string Subject { get; init; }
    public required string Name { get; set; }
    public required Segment[] Segments { get; init; }
    public string Poster { get; init; } = "";
    public string Group { get; init; } = "";
    public DateTime Posted { get; init; }
    private long _total = -1;
    public long TotalBytes => _total >= 0 ? _total : _total = Segments.Sum(s => s.Bytes);
    public bool IsPar2 => Name.EndsWith(".par2", StringComparison.OrdinalIgnoreCase);

    /// <summary>Recovery volume that is only fetched when a repair needs it.</summary>
    public bool Deferred { get; set; }
    public bool Finished { get; internal set; }
    public string? FinalPath { get; internal set; }
    /// <summary>MD5 of the whole file, collected during the download. Null when articles are missing.</summary>
    public byte[]? Md5 { get; internal set; }

    /// <summary>Waiting articles, one queue per server.</summary>
    internal Queue<Segment>[] Pending = [];
    internal readonly object IoLock = new();
    internal FileHasher? Hasher;
    internal Microsoft.Win32.SafeHandles.SafeFileHandle? Handle;
    internal bool Dirty;
    internal string TempName => $"{Index:D4}.part";
    internal bool AllTerminal => Array.TrueForAll(Segments, s => s.State >= SegmentState.Done);
    public int MissingCount => Segments.Count(s => s.State == SegmentState.Missing);
    public long MissingBytes => Segments.Where(s => s.State == SegmentState.Missing).Sum(s => s.Bytes);
    /// <summary>What really arrived.</summary>
    public long LoadedBytes => Segments.Where(s => s.State == SegmentState.Done).Sum(s => s.Bytes);
    /// <summary>Settled, so nothing is left to do for it: arrived or missing.</summary>
    public long DoneBytes => Finished ? TotalBytes : Segments.Where(s => s.State >= SegmentState.Done).Sum(s => s.Bytes);
}

public enum JobStage { Downloading, Checking, Repairing, Unpacking, Done, NeedsPassword, Failed }

public sealed class NzbJob
{
    public long Id { get; internal set; }
    public required string Name { get; init; }
    public string? Password { get; set; }
    public required List<NzbFile> Files { get; init; }
    public string Folder { get; set; } = "";
    /// <summary>The imported NZB file, so it can be deleted when the job is done.</summary>
    public string NzbPath { get; set; } = "";
    public string Group => Files.Select(f => f.Group).FirstOrDefault(g => g.Length > 0) ?? "";
    public bool Paused { get; set; }
    public bool DownloadFinished { get; internal set; }
    public JobStage Stage { get; set; }
    public string Message { get; set; } = "";
    /// <summary>Progress of the current repair or unpack step.</summary>
    public int Percent { get; set; }
    /// <summary>The files were verified or repaired, only unpacking is left.</summary>
    public bool Repaired { get; internal set; }
    /// <summary>The file that shows whether the archive can be opened. It is downloaded before all others.</summary>
    internal NzbFile? First;
    internal volatile bool Removed;
    internal string SourceXml = "";
}
