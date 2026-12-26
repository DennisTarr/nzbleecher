namespace NzbLeecher.Core;

/// <summary>
/// Downloads the queue. Rule: an article is pending, leased to one worker, done or missing, and a worker always
/// gives its lease back. Completion is derived from the article states only.
/// </summary>
public sealed class DownloadEngine : IAsyncDisposable
{
    private const int MaxFailures = 6;
    private const int BackupConnectAttempts = 4;
    private readonly IReadOnlyList<ServerSettings> _servers;
    private readonly QueueStore _store;
    private readonly List<NzbJob> _jobs;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _tasks = [];
    private TaskCompletionSource _pulse = NewPulse();
    private volatile bool _paused;

    public SpeedMeter Meter { get; } = new();
    public ConnectionInfo[] Connections { get; }
    /// <summary>Received bytes of each server, in the order of the levels. Together they are Meter.</summary>
    public SpeedMeter[] ServerMeters { get; }
    public event Action<NzbJob, NzbFile>? FileFinished;
    public event Action<NzbJob>? JobDownloaded;
    /// <summary>Given up because the servers do not have the post.</summary>
    public event Action<NzbJob>? JobGivenUp;
    public event Action<string>? Log;

    public DownloadEngine(ServerSettings server, QueueStore store) : this([server], store) { }

    /// <summary>The first server is the main one. The others are only asked for articles the servers before them lack.</summary>
    public DownloadEngine(IReadOnlyList<ServerSettings> servers, QueueStore store)
    {
        _servers = servers;
        _store = store;
        ServerMeters = servers.Select(_ => new SpeedMeter(Meter)).ToArray();
        Connections = servers.SelectMany((s, level) => Enumerable.Range(1, s.Connections).Select(i => new ConnectionInfo(s.Host, i, level))).ToArray();
        _jobs = store.Load();
        foreach (var job in _jobs) Prepare(job);
    }

    public IReadOnlyList<NzbJob> Jobs { get { lock (_lock) return _jobs.ToArray(); } }
    public bool Paused { get => _paused; set { _paused = value; Pulse(); } }

    public void Start()
    {
        // A crash can hit between the last article and the completion step, so completion is checked at start as well.
        foreach (var job in Jobs)
        {
            foreach (var f in job.Files) TryFinish(job, f);
            CheckJob(job);
            CheckHopeless(job);
        }
        for (int i = 0; i < Connections.Length; i++) { int n = i; _tasks.Add(Task.Run(() => WorkerAsync(n))); }
        _tasks.Add(Task.Run(SaveLoopAsync));
    }

    public void Add(NzbJob job, string downloadRoot)
    {
        string folder = Path.Combine(downloadRoot, job.Name);
        for (int n = 2; Directory.Exists(folder); n++) folder = Path.Combine(downloadRoot, $"{job.Name} ({n})");
        Directory.CreateDirectory(folder);
        job.Folder = folder;
        Prepare(job);
        _store.Add(job);
        lock (_lock) { _jobs.Add(job); _store.SaveOrder(_jobs); }
        Pulse();
    }

    /// <summary>Queues recovery volumes that were held back.</summary>
    public void Release(NzbJob job, IEnumerable<NzbFile> files)
    {
        var list = files.Where(f => f.Deferred).ToList();
        if (list.Count == 0) return;
        lock (_lock)
        {
            foreach (var f in list) { f.Deferred = false; f.Dirty = true; }
            job.DownloadFinished = false;
        }
        Pulse();
    }

    /// <summary>Resuming a download that waits for its password downloads it anyway.</summary>
    public void SetPaused(NzbJob job, bool paused)
    {
        lock (_lock)
        {
            job.Paused = paused;
            if (!paused && job is { Stage: JobStage.NeedsPassword, DownloadFinished: false }) { job.Stage = JobStage.Downloading; job.Message = ""; }
        }
        _store.Save(job, []);
        Pulse();
    }

    /// <summary>Pauses a running download until its password is known. False when it is too late for that.</summary>
    internal bool WaitForPassword(NzbJob job, string message)
    {
        lock (_lock)
        {
            if (job.DownloadFinished || job.Removed || job.Stage is not (JobStage.Downloading or JobStage.NeedsPassword)) return false;
            job.Paused = true;
            job.Stage = JobStage.NeedsPassword;
            job.Message = message;
        }
        _store.Save(job, []);
        return true;
    }

    /// <summary>Takes a job off the queue. Unfinished part files are deleted, finished files stay.</summary>
    public void Remove(NzbJob job)
    {
        lock (_lock)
        {
            if (!_jobs.Remove(job)) return;
            job.Removed = true;
            foreach (var f in job.Files) foreach (var p in f.Pending) p.Clear();
        }
        _store.Remove(job);
        foreach (var f in job.Files.Where(f => !f.Finished))
            lock (f.IoLock)
            {
                f.Handle?.Dispose(); f.Handle = null;
                f.Hasher?.Dispose(); f.Hasher = null;
                try { File.Delete(Path.Combine(job.Folder, f.TempName)); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            }
        try { if (Directory.Exists(job.Folder) && !Directory.EnumerateFileSystemEntries(job.Folder).Any()) Directory.Delete(job.Folder); }
        catch (IOException) { }
    }

    /// <summary>Moves jobs by one place (-1, +1) or to the ends (int.MinValue, int.MaxValue).</summary>
    public void Move(IReadOnlyCollection<NzbJob> jobs, int by)
    {
        lock (_lock)
        {
            if (by is int.MinValue or int.MaxValue)
            {
                var picked = _jobs.Where(jobs.Contains).ToList();
                _jobs.RemoveAll(jobs.Contains);
                if (by < 0) _jobs.InsertRange(0, picked); else _jobs.AddRange(picked);
            }
            else if (by < 0) { for (int i = 1; i < _jobs.Count; i++) if (jobs.Contains(_jobs[i]) && !jobs.Contains(_jobs[i - 1])) (_jobs[i], _jobs[i - 1]) = (_jobs[i - 1], _jobs[i]); }
            else for (int i = _jobs.Count - 2; i >= 0; i--) if (jobs.Contains(_jobs[i]) && !jobs.Contains(_jobs[i + 1])) (_jobs[i], _jobs[i + 1]) = (_jobs[i + 1], _jobs[i]);
            _store.SaveOrder(_jobs);
        }
    }

    internal void SaveJob(NzbJob job) => _store.Save(job, []);

    private void Prepare(NzbJob job)
    {
        job.First = Unpacker.FirstVolume(job.Files);
        foreach (var f in job.Files.Where(f => !f.Finished))
        {
            if (!File.Exists(Path.Combine(job.Folder, f.TempName)))
                foreach (var s in f.Segments.Where(s => s.State == SegmentState.Done)) s.State = SegmentState.Pending;
            f.Pending = _servers.Select(_ => new Queue<Segment>()).ToArray();
            foreach (var s in f.Segments.Where(s => s.State < SegmentState.Done)) { s.State = SegmentState.Pending; s.Level = 0; f.Pending[0].Enqueue(s); }
        }
    }

    private (NzbJob Job, NzbFile File)? FindWork(int level)
    {
        if (_paused) return null;
        foreach (var job in _jobs)
            if (!job.Paused && !job.DownloadFinished)
            {
                if (job.First is { Deferred: false, Finished: false } first && first.Pending[level].Count > 0) return (job, first);
                foreach (var f in job.Files)
                    if (!f.Deferred && !f.Finished && f.Pending[level].Count > 0) return (job, f);
            }
        return null;
    }

    private async Task WorkerAsync(int index)
    {
        var ct = _stop.Token;
        var info = Connections[index];
        var server = _servers[info.Level];
        string name = $"{info.Server} #{info.Number}";
        NntpConnection? connection = null;
        int connectFailures = 0;
        long idleSince = Environment.TickCount64;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Task pulse;
                bool work;
                lock (_lock) { pulse = _pulse.Task; work = FindWork(info.Level) is not null; }
                if (!work)
                {
                    if (connection is not null && Environment.TickCount64 - idleSince > 30_000) { info.Link = null; connection.Dispose(); connection = null; }
                    info.Rest(connection is not null ? "Online ( waiting )" : info.Level > 0 ? "Offline ( connect on demand )" : "Offline ( idle )");
                    await Task.WhenAny(pulse, Task.Delay(1000, ct)); // the delay also covers a lost signal
                    continue;
                }
                if (connection is null)
                {
                    info.Rest("Connecting ...");
                    var fresh = new NntpConnection(server, ServerMeters[info.Level]);
                    try { await fresh.ConnectAsync(ct); info.Link = connection = fresh; connectFailures = 0; }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        fresh.Dispose();
                        connectFailures++;
                        info.Rest(e.Message, error: true);
                        if (connectFailures == 1) Log?.Invoke($"{name}: {e.Message}");
                        // An unusable backup server must not keep downloads waiting: go on without it.
                        if (info.Level > 0 && connectFailures >= BackupConnectAttempts) SkipServer(info.Level);
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(connectFailures, 6))), ct);
                        continue;
                    }
                }

                NzbJob job; NzbFile file; Segment segment;
                lock (_lock)
                {
                    if (FindWork(info.Level) is not { } w) continue;
                    (job, file) = w;
                    segment = file.Pending[info.Level].Dequeue();
                    segment.State = SegmentState.Leased;
                }
                var result = SegmentState.Pending;
                try
                {
                    info.Begin(job, file, segment);
                    result = await FetchAsync(connection, job, file, segment, ct);
                }
                catch (DiskException e)
                {
                    Paused = true;
                    Log?.Invoke("Paused, cannot write to disk: " + e.Message);
                }
                catch (InvalidDataException e)
                {
                    if (++segment.Failures >= MaxFailures / 2) { result = SegmentState.Missing; Log?.Invoke($"{file.Name} part {segment.Number}: {e.Message}"); }
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    info.Link = null;
                    connection.Dispose();
                    connection = null;
                    if (++segment.Failures >= MaxFailures) { result = SegmentState.Missing; Log?.Invoke($"{file.Name} part {segment.Number}: {e.Message}"); }
                }
                finally { info.End(); Return(file, segment, result, job.Removed); }
                if (job.Removed) continue;
                TryFinish(job, file);
                CheckJob(job);
                if (segment.State == SegmentState.Missing) CheckHopeless(job);
                idleSince = Environment.TickCount64;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { Log?.Invoke($"{name} stopped unexpectedly: {e}"); }
        finally { info.Link = null; connection?.Dispose(); info.Rest("Closed"); }
    }

    private static async Task<SegmentState> FetchAsync(NntpConnection connection, NzbJob job, NzbFile file, Segment segment, CancellationToken ct)
    {
        var body = await connection.BodyAsync(segment.MessageId, ct);
        if (body is null) return SegmentState.Missing;
        var data = body.Value;
        var part = YEnc.Decode(data.Span);
        string? name = NzbParser.NameFromArticle(file.Subject, part.Name);
        try
        {
            lock (file.IoLock)
            {
                if (job.Removed) return SegmentState.Pending;
                if (name is not null && file.Name != name) { file.Name = name; file.Dirty = true; }
                file.Handle ??= File.OpenHandle(Path.Combine(job.Folder, file.TempName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
            }
            await RandomAccess.WriteAsync(file.Handle, data[..part.Length], part.Offset, ct);
            segment.Offset = part.Offset;
            segment.Length = part.Length;
            lock (file.IoLock)
            {
                if (job.Removed || file.Handle is null) return SegmentState.Pending;
                segment.State = SegmentState.Done; // only after the write
                (file.Hasher ??= new FileHasher()).Advance(file, file.Handle, segment, data.Span[..part.Length]);
            }
        }
        catch (ObjectDisposedException) when (job.Removed) { return SegmentState.Pending; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new DiskException(e.Message); }
        return SegmentState.Done;
    }

    private void Return(NzbFile file, Segment segment, SegmentState result, bool removed)
    {
        lock (_lock)
        {
            if (result == SegmentState.Missing && segment.Level + 1 < _servers.Count)
            {   // not here: ask the next server
                segment.Level++;
                segment.Failures = 0;
                result = SegmentState.Pending;
            }
            segment.State = result;
            file.Dirty = true;
            if (result == SegmentState.Pending && !removed) file.Pending[segment.Level].Enqueue(segment);
        }
        if (result == SegmentState.Pending) Pulse();
    }

    /// <summary>Hands everything that waits for this server to the next one, or counts it as missing.</summary>
    private void SkipServer(int level)
    {
        var touched = new List<(NzbJob Job, NzbFile File)>();
        lock (_lock)
            foreach (var job in _jobs)
                foreach (var f in job.Files.Where(f => !f.Finished && f.Pending[level].Count > 0))
                {
                    touched.Add((job, f));
                    while (f.Pending[level].TryDequeue(out var s)) Return(f, s, SegmentState.Missing, false);
                }
        if (touched.Count > 0) Log?.Invoke($"{_servers[level].Host} is not usable, continuing without it");
        foreach (var (job, f) in touched) { TryFinish(job, f); CheckJob(job); CheckHopeless(job); }
    }

    private void TryFinish(NzbJob job, NzbFile file)
    {
        lock (_lock)
        {
            if (file.Finished || !file.AllTerminal) return;
            lock (file.IoLock)
            {
                if (file.Hasher is null && file.MissingCount == 0)
                {   // resumed after a crash: nothing was hashed in this session
                    file.Handle ??= File.OpenHandle(Path.Combine(job.Folder, file.TempName), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    file.Hasher = new FileHasher();
                    file.Hasher.Advance(file, file.Handle, file.Segments[0], default);
                }
                file.Md5 = file.Hasher?.Finish(file);
                file.Hasher?.Dispose();
                file.Hasher = null;
                file.Handle?.Dispose();
                file.Handle = null;
                string temp = Path.Combine(job.Folder, file.TempName);
                if (File.Exists(temp))
                {
                    string target = Path.Combine(job.Folder, file.Name);
                    for (int n = 2; File.Exists(target); n++)
                        target = Path.Combine(job.Folder, $"{Path.GetFileNameWithoutExtension(file.Name)} ({n}){Path.GetExtension(file.Name)}");
                    try { File.Move(temp, target); file.FinalPath = target; }
                    catch (IOException e) { Log?.Invoke($"{file.Name}: rename failed, keeping {file.TempName}: {e.Message}"); file.FinalPath = temp; }
                }
                file.Finished = true;
                file.Dirty = true;
            }
        }
        _store.Save(job, [file]);
        FileFinished?.Invoke(job, file);
    }

    private void CheckJob(NzbJob job)
    {
        lock (_lock)
        {
            if (job.DownloadFinished || !job.Files.TrueForAll(f => f.Finished || f.Deferred)) return;
            job.DownloadFinished = true;
        }
        _store.Save(job, []);
        JobDownloaded?.Invoke(job);
    }

    /// <summary>
    /// Stops a download whose articles are gone instead of asking for each of them, which can take many minutes. Careful on purpose: most of
    /// what was asked for is missing, it is a real part of the post, and more than all repair files together could replace.
    /// </summary>
    private void CheckHopeless(NzbJob job)
    {
        lock (_lock)
        {
            if (job.DownloadFinished || job.Removed) return;
            int missing = 0, settled = 0;
            long lost = 0, data = 0, repair = 0;
            foreach (var f in job.Files)
            {
                foreach (var s in f.Segments)
                    if (s.State >= SegmentState.Done) { settled++; if (s.State == SegmentState.Missing) missing++; }
                if (f.IsPar2) repair += f.TotalBytes - f.MissingBytes; else { data += f.TotalBytes; lost += f.MissingBytes; }
            }
            if (missing < 50 || missing * 2 < settled || lost * 10 <= data || lost <= repair) return;
            job.Stage = JobStage.Failed;
            job.Message = $"Not on your servers: {missing:N0} of {settled:N0} checked articles are missing, too many to repair";
            job.DownloadFinished = true;
        }
        _store.Save(job, []);
        JobGivenUp?.Invoke(job);
    }

    /// <summary>Asks for the missing articles of a failed download again. False when nothing is missing.</summary>
    internal bool AskAgain(NzbJob job)
    {
        lock (_lock)
        {
            if (!_jobs.Contains(job) || job.Stage != JobStage.Failed || !job.DownloadFinished || job.Repaired) return false;
            var files = job.Files.Where(f => !f.Deferred && f.MissingCount > 0).ToList();
            if (files.Count == 0) return false;
            foreach (var f in files)
                lock (f.IoLock)
                {
                    string temp = Path.Combine(job.Folder, f.TempName);
                    if (f.Finished)
                    {   // the incomplete file becomes the part file again
                        if (f.FinalPath is { } path && path != temp && File.Exists(path)) File.Move(path, temp, true);
                        f.Finished = false; f.FinalPath = null; f.Md5 = null;
                    }
                    if (f.Pending.Length == 0) f.Pending = _servers.Select(_ => new Queue<Segment>()).ToArray();
                    bool lost = !File.Exists(temp);
                    foreach (var s in f.Segments.Where(s => s.State == SegmentState.Missing || (lost && s.State == SegmentState.Done)))
                    { s.State = SegmentState.Pending; s.Level = 0; s.Failures = 0; f.Pending[0].Enqueue(s); }
                    f.Dirty = true;
                }
            job.Stage = JobStage.Downloading;
            job.Message = "";
            job.DownloadFinished = false;
        }
        _store.Save(job, job.Files);
        Pulse();
        return true;
    }

    private async Task SaveLoopAsync()
    {
        try { while (true) { await Task.Delay(1000, _stop.Token); SaveDirty(); } }
        catch (OperationCanceledException) { }
    }

    private void SaveDirty()
    {
        foreach (var job in Jobs)
        {
            List<NzbFile> dirty;
            lock (_lock) { dirty = job.Files.Where(f => f.Dirty).ToList(); dirty.ForEach(f => f.Dirty = false); }
            if (dirty.Count > 0) _store.Save(job, dirty);
        }
    }

    private static TaskCompletionSource NewPulse() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Pulse() { TaskCompletionSource old; lock (_lock) { old = _pulse; _pulse = NewPulse(); } old.TrySetResult(); }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await Task.WhenAll(_tasks);
        SaveDirty();
        foreach (var f in Jobs.SelectMany(j => j.Files)) lock (f.IoLock) { f.Handle?.Dispose(); f.Handle = null; f.Hasher?.Dispose(); f.Hasher = null; }
        _stop.Dispose();
    }

    private sealed class DiskException(string message) : Exception(message);
}
