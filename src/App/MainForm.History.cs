using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>Finished downloads and the check for posts that are already there.</summary>
public sealed partial class MainForm
{
    private readonly object _historyLock = new();
    private List<HistoryItem> _history = []; // newest first, replaced and never changed
    private KnownPosts? _known;
    private bool _started;

    private void LoadHistory()
    {
        _store.MoveFinished();
        if (!_started && !_settings.KeepHistory) _store.ClearHistory();
        _started = true;
        lock (_historyLock) { _history = _store.LoadHistory(); _known = null; }
    }

    // called by the unpacker, not on the window thread
    private void Remember(NzbJob job)
    {
        if (!_engine.Jobs.Contains(job)) return;
        var item = HistoryItem.From(job, DateTime.UtcNow);
        _store.AddHistory(item);
        lock (_historyLock) { _history = [item, .. _history.Where(h => h.Id != item.Id)]; _known = null; }
    }

    private void Forget(IReadOnlyCollection<HistoryItem> items)
    {
        if (items.Count == 0) return;
        var ids = items.Select(i => i.Id).ToHashSet();
        _store.RemoveHistory(ids);
        lock (_historyLock) { _history = _history.Where(h => !ids.Contains(h.Id)).ToList(); _known = null; }
    }

    /// <summary>Clear: the finished downloads leave the Unpacker list, and nothing about them stays stored.</summary>
    private void ClearHistory()
    {
        var done = _engine.Jobs.Where(j => j.Stage == JobStage.Done).ToList();
        bool all = _settings.ClearEverything;
        if (!all && done.Count + _history.Count == 0 && !_matches.Exists(m => m.State is MatchState.Added or MatchState.Had)) return;
        if (MessageBox.Show(this, (all ? "Empty this list and delete the whole history, the log, finished link searches and the download names in the password list?\n\nThe downloaded files and the passwords stay." : "Empty this list and delete the whole history?\n\nThe downloaded files stay.") + " The program can then no longer warn you about posts you already have.", Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        done.ForEach(_engine.Remove);
        _store.ClearHistory();
        lock (_historyLock) { _history = []; _known = null; }
        IgnoreMatches(_matches.Where(m => m.State is MatchState.Added or MatchState.Had).ToList());
        _unpack.SelectedIndices.Clear();
        if (!all) return;
        _searchJobs.RemoveAll(j => !j.Running);
        _searches.SelectedIndices.Clear();
        _settings.ForgetNames();
        _settings.Save();
        DeleteLog();
    }

    private KnownPosts Known
    {
        get
        {
            lock (_historyLock)
                return _known ??= new KnownPosts([.. _history, .. _engine.Jobs.Where(j => j.Stage != JobStage.Done).Select(j => HistoryItem.From(j, default))]);
        }
    }

    private void KnownChanged() { lock (_historyLock) _known = null; }

    /// <summary>Adds the downloads. Asks once about all that are already in the list or in the history.</summary>
    private int AddJobs(IReadOnlyCollection<NzbJob> jobs)
    {
        var again = new List<(NzbJob Job, HistoryItem Old)>();
        int added = 0;
        foreach (var j in jobs)
            if (Known.Find(j) is { } old) again.Add((j, old)); else { AddJob(j); added++; }
        if (again.Count == 0) return added;
        static string When(HistoryItem h) => h.Finished == default ? "is in the list" : $"downloaded {h.Finished.ToLocalTime():dd.MM.yyyy HH:mm}";
        string text = again.Count == 1 ? $"You already have this post:\n\n{again[0].Old.Name}\n({When(again[0].Old)})\n\nDownload it again?"
            : $"You already have {again.Count} of these posts:\n\n{string.Join("\n", again.Take(10).Select(a => $"{a.Old.Name} ({When(a.Old)})"))}{(again.Count > 10 ? "\n..." : "")}\n\nDownload them again?";
        if (MessageBox.Show(this, text, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return added;
        foreach (var (j, _) in again) { AddJob(j); added++; }
        return added;
    }
}
