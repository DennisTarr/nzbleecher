using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace NzbLeecher.Core;

public sealed record PostOptions(bool Unpack = true, bool DeleteArchives = true, bool DeletePar2 = true, bool CheckPassword = true);

/// <summary>
/// Check, repair, unpack and clean up, one job at a time. Every pass starts from what is on disk, so a pass can be
/// repeated after a restart or after more recovery volumes have arrived.
/// </summary>
public sealed partial class PostProcessor : IAsyncDisposable
{
    private readonly DownloadEngine _engine;
    private readonly Func<IEnumerable<string>> _savedPasswords;
    private readonly Func<PostOptions> _options;
    private readonly Channel<NzbJob> _queue = Channel.CreateUnbounded<NzbJob>();
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Task> _checks = new();

    [GeneratedRegex(@"\.vol\d+[+-](\d+)\.par2$", RegexOptions.IgnoreCase)] private static partial Regex VolumeBlocks();
    [GeneratedRegex(@"You need (\d+) more recovery blocks")] private static partial Regex BlocksNeeded();

    /// <summary>How often the external PAR2 program ran. Intact sets must not need it.</summary>
    public int Par2Runs { get; private set; }
    public event Action<NzbJob>? Changed;
    public event Action<NzbJob, string>? PasswordWorked;

    public PostProcessor(DownloadEngine engine, Func<IEnumerable<string>> savedPasswords, Func<PostOptions>? options = null)
    {
        _options = options ?? (() => new PostOptions());
        _engine = engine;
        _savedPasswords = savedPasswords;
        engine.JobDownloaded += job => _queue.Writer.TryWrite(job);
        engine.FileFinished += (job, file) =>
        {
            if (file == job.First && !job.DownloadFinished && job.Stage == JobStage.Downloading && file is { MissingCount: 0, FinalPath: not null } && _options() is { Unpack: true, CheckPassword: true }) StartCheck(job, file);
        };
        engine.JobGivenUp += job => Changed?.Invoke(job);
    }

    public void Start()
    {
        foreach (var job in _engine.Jobs.Where(j => j.DownloadFinished && j.Stage < JobStage.Done)) _queue.Writer.TryWrite(job);
        _loop = Task.Run(LoopAsync);
    }

    public void Retry(NzbJob job, string? password = null)
    {
        if (!string.IsNullOrEmpty(password)) job.Password = password;
        if (job is { Stage: JobStage.NeedsPassword, DownloadFinished: false })
        {   // stopped after the first volume
            if (job.First is { Finished: true, FinalPath: { } path } first && File.Exists(path)) StartCheck(job, first); else _engine.SetPaused(job, false);
            return;
        }
        if (_engine.AskAgain(job)) return; // the check follows when they are there
        if (job.DownloadFinished) _queue.Writer.TryWrite(job);
    }

    private IEnumerable<string?> Passwords(NzbJob job)
    {
        var passwords = new List<string?>();
        if (!string.IsNullOrEmpty(job.Password)) passwords.Add(job.Password);
        passwords.Add(null);
        passwords.AddRange(_savedPasswords().Where(p => p.Length > 0));
        return passwords.Distinct();
    }

    // Beside the loop, which can be busy with another job for minutes. One after the other for the same job.
    private void StartCheck(NzbJob job, NzbFile first) =>
        _checks.AddOrUpdate(job.Id, _ => Task.Run(() => CheckFirstAsync(job, first)), (_, before) => before.ContinueWith(_ => CheckFirstAsync(job, first), TaskScheduler.Default).Unwrap());

    /// <summary>Stops the download when the first volume shows that no known password opens the archive. In doubt it goes on.</summary>
    private async Task CheckFirstAsync(NzbJob job, NzbFile first)
    {
        try
        {
            if (first.FinalPath is not { } path || job.Removed) return;
            var passwords = Passwords(job).ToList();
            var (opens, password) = await Unpacker.CheckFirstAsync(path, passwords, _stop.Token);
            if (job.Removed) return;
            if (!opens)
            {
                int tried = passwords.Count(p => p is not null);
                string message = tried == 0 ? "A password is needed, download paused" : $"None of the known passwords fits ({tried} tried), download paused";
                if (_engine.WaitForPassword(job, message)) Changed?.Invoke(job);
                return;
            }
            if (password is not null) { job.Password = password; _engine.SaveJob(job); }
            if (job is { Stage: JobStage.NeedsPassword, DownloadFinished: false }) { _engine.SetPaused(job, false); Changed?.Invoke(job); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { } // cannot be checked: the download goes on
    }

    private async Task LoopAsync()
    {
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(_stop.Token))
            {
                if (!job.DownloadFinished || job.Removed || job.Stage == JobStage.Done) continue;
                if (_checks.TryRemove(job.Id, out var check)) await check; // it still has the first volume open
                try { await ProcessAsync(job, _stop.Token); }
                catch (Exception e) when (!_stop.IsCancellationRequested) { Set(job, JobStage.Failed, e.Message); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Set(NzbJob job, JobStage stage, string message = "")
    {
        job.Stage = stage;
        job.Message = message;
        job.Percent = 0;
        _engine.SaveJob(job);
        Changed?.Invoke(job);
    }

    private async Task ProcessAsync(NzbJob job, CancellationToken ct)
    {
        if (!job.Repaired && !await CheckAndRepairAsync(job, ct)) return;
        await UnpackAsync(job, ct);
    }

    /// <summary>True when the files are good. False when the job failed or waits for recovery volumes.</summary>
    private async Task<bool> CheckAndRepairAsync(NzbJob job, CancellationToken ct)
    {
        Set(job, JobStage.Checking);
        int missing = job.Files.Where(f => f.Finished).Sum(f => f.MissingCount);
        var present = job.Files.Where(f => f.Finished && f.FinalPath is not null && File.Exists(f.FinalPath)).ToList();
        var sets = Par2Set.Read(present.Select(f => f.FinalPath!).Where(Par2Set.IsPar2));

        if (sets.Count == 0)
        {
            if (missing == 0) return true;
            if (job.Files.Where(f => f.Deferred).MinBy(f => f.TotalBytes) is { } index)
            {   // the index file itself is damaged, any volume contains the same file list
                Fetch(job, [index], "PAR2 index damaged, fetching a recovery volume");
                return false;
            }
            Set(job, JobStage.Failed, $"{missing} articles missing and no PAR2 files");
            return false;
        }

        foreach (var set in sets)
        {
            var bad = set.Targets.Values.Where(t => !TryMatch(job, present, t)).ToList();
            if (bad.Count == 0) continue; // proven by the hashes from the download, nothing is read again

            int released = Blocks(job.Files.Where(f => !f.Deferred));
            if (released == 0 && missing > 0 && set.SliceSize > 0)
            {   // estimate from the missing articles, saves one full scan
                long blocks = job.Files.Where(f => f.Finished && !f.IsPar2).SelectMany(f => f.Segments)
                    .Where(s => s.State == SegmentState.Missing).Sum(s => s.Bytes / set.SliceSize + 2);
                var first = Choose(job, blocks);
                if (first.Count > 0) { Fetch(job, first, $"{missing} articles missing, fetching recovery data"); return false; }
            }

            Set(job, JobStage.Repairing, $"{bad.Count} damaged or missing files");
            Par2Runs++;
            string index = set.Sources.MinBy(s => new FileInfo(s).Length)!;
            var others = Directory.EnumerateFiles(job.Folder).Where(f => f != index && !f.EndsWith(".part", StringComparison.Ordinal));
            var before = Directory.GetFiles(job.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var (code, output) = await Tools.RunAsync("par2.exe",
                ["r", "-B" + job.Folder, "--", index, .. others], job.Folder, p => Progress(job, p), ct);
            if (code == 0)
            {   // par2 keeps the damaged originals as name.1
                foreach (string f in Directory.GetFiles(job.Folder).Where(f => !before.Contains(f) && f.EndsWith(".1", StringComparison.Ordinal) && before.Contains(f[..^2]))) File.Delete(f);
                continue;
            }

            if (BlocksNeeded().Match(output) is { Success: true } m)
            {
                int needed = int.Parse(m.Groups[1].Value);
                var more = Choose(job, needed);
                if (more.Count > 0) { Fetch(job, more, $"{needed} more recovery blocks needed"); return false; }
                Set(job, JobStage.Failed, $"Cannot repair, {needed} recovery blocks short");
                return false;
            }
            Set(job, JobStage.Failed, $"PAR2 repair failed (exit code {code})");
            return false;
        }
        job.Repaired = true;
        _engine.SaveJob(job);
        return true;
    }

    private void Fetch(NzbJob job, List<NzbFile> files, string message)
    {
        Set(job, JobStage.Downloading, message);
        _engine.Release(job, files); // JobDownloaded starts the next pass
    }

    /// <summary>Finds the downloaded file by content and gives it its real name if it was obfuscated.</summary>
    private static bool TryMatch(NzbJob job, List<NzbFile> present, Par2Target target)
    {
        string wanted = Path.Combine(job.Folder, NzbParser.SafeName(target.Name, "file"));
        var matches = present.Where(f => f.Md5 is not null && f.Md5.AsSpan().SequenceEqual(target.Md5)).ToList();
        if (matches.Any(f => string.Equals(f.FinalPath, wanted, StringComparison.OrdinalIgnoreCase))) return true;
        if (matches.Count == 0 || File.Exists(wanted)) return false;
        File.Move(matches[0].FinalPath!, wanted);
        matches[0].FinalPath = wanted;
        matches[0].Name = Path.GetFileName(wanted);
        matches[0].Dirty = true;
        return true;
    }

    private static int BlocksOf(NzbFile f) => VolumeBlocks().Match(f.Name) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int n) ? n : 0;
    private static int Blocks(IEnumerable<NzbFile> files) => files.Sum(BlocksOf);

    /// <summary>Held back volumes that cover the needed blocks with little excess.</summary>
    private static List<NzbFile> Choose(NzbJob job, long needed)
    {
        var free = job.Files.Where(f => f.Deferred).OrderBy(BlocksOf).ToList();
        var chosen = new List<NzbFile>();
        while (needed > 0 && free.Count > 0)
        {
            var pick = free.FirstOrDefault(f => BlocksOf(f) >= needed) ?? free[^1];
            free.Remove(pick);
            chosen.Add(pick);
            needed -= Math.Max(1, BlocksOf(pick));
        }
        return chosen;
    }

    private async Task UnpackAsync(NzbJob job, CancellationToken ct)
    {
        var options = _options();
        if (!options.Unpack) { Set(job, JobStage.Done, "Not unpacked, switched off in the settings"); return; }
        string temp = Path.Combine(job.Folder, "_unpack");
        var notes = new List<string>();
        foreach (var archive in Unpacker.Find(job.Folder))
        {
            Set(job, JobStage.Unpacking, Path.GetFileName(archive.First));
            var (result, message, used) = await Unpacker.ExtractAsync(archive, temp, Passwords(job), p => Progress(job, p), ct);
            if (result != UnpackResult.Ok)
            {
                Set(job, result == UnpackResult.NeedsPassword ? JobStage.NeedsPassword : JobStage.Failed, $"{Path.GetFileName(archive.First)}: {message}");
                return;
            }
            if (!string.IsNullOrEmpty(used)) { job.Password = used; PasswordWorked?.Invoke(job, used); }
            if (message.Length > 0) notes.Add($"{Path.GetFileName(archive.First)}: {message}, archive kept");
            // Archives go first: a file inside may have the same name as its archive.
            var aside = (options.DeleteArchives && message.Length == 0 ? archive.Parts : []).Select(p => (From: p, To: p + ".unpacked")).ToList();
            foreach (var (from, to) in aside) File.Move(from, to, true);
            foreach (string entry in Directory.EnumerateFileSystemEntries(temp).ToList())
            {
                string target = Path.Combine(job.Folder, Path.GetFileName(entry));
                for (int n = 2; Path.Exists(target); n++)
                    target = Path.Combine(job.Folder, $"{Path.GetFileNameWithoutExtension(entry)} ({n}){Path.GetExtension(entry)}");
                Directory.Move(entry, target); // works for files as well
            }
            Directory.Delete(temp, true);
            foreach (var (_, to) in aside) File.Delete(to);
        }
        if (options.DeletePar2) foreach (string par in Directory.EnumerateFiles(job.Folder).Where(Par2Set.IsPar2).ToList()) File.Delete(par);
        Set(job, JobStage.Done, string.Join("; ", notes));
    }

    private void Progress(NzbJob job, int percent)
    {
        if (job.Percent == percent) return;
        job.Percent = percent;
        Changed?.Invoke(job);
    }

    public async ValueTask DisposeAsync() { _stop.Cancel(); await _loop; await Task.WhenAll(_checks.Values); _stop.Dispose(); }
}
