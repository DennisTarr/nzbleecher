using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>Keeps accounts at search sites alive: NZBKing deletes them after 30 days without use.</summary>
public sealed partial class MainForm
{
    private DateTime _nextAccountCheck = DateTime.UtcNow.AddMinutes(1); // the network can need a moment after the start of Windows
    private DateTime _accountWarning;

    private void BuildAccounts() => NzbKing.Used += AccountUsed;

    /// <summary>Every signed-in use counts, also a normal search.</summary>
    private void AccountUsed(string user)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            foreach (var e in (_settings.SearchEngines ?? []).Where(e => e.Kind == EngineKind.NzbKing && e.User == user))
            {
                bool save = e.LastUsed is not { } t || DateTime.UtcNow - t > TimeSpan.FromHours(1);
                e.LastUsed = DateTime.UtcNow;
                if (save) _settings.Save();
            }
        });
    }

    private void TickAccounts()
    {
        if (DateTime.UtcNow < _nextAccountCheck) return;
        _nextAccountCheck = DateTime.UtcNow.AddHours(1);
        foreach (var e in (_settings.SearchEngines ?? []).Where(e => e.Kind == EngineKind.NzbKing && e.Enabled && e.HasAccount && NzbKing.IsDue(e.LastUsed, DateTime.UtcNow)).ToList())
            _ = KeepAccountAsync(e);
    }

    private async Task KeepAccountAsync(EngineEntry e)
    {
        try
        {
            await new NzbKing(SearchJob.Http, e.ToEngine()).KeepAliveAsync(_stop.Token);
            Log($"{e.Name}: account used, so that it does not expire");
        }
        catch (Exception) when (_closing) { }
        catch (Exception x)
        {
            string why = x is TaskCanceledException ? "no answer in time" : x.Message;
            bool refused = x is InvalidOperationException;
            _nextAccountCheck = DateTime.UtcNow.AddHours(refused ? 24 : 6);
            double days = e.LastUsed is { } t ? (DateTime.UtcNow - t).TotalDays : 0;
            Log($"{e.Name}: the account could not be used: {why}");
            if ((!refused && days < 20) || DateTime.UtcNow - _accountWarning < TimeSpan.FromHours(20)) return;
            _accountWarning = DateTime.UtcNow;
            _tray.ShowBalloonTip(15000, $"{e.Name} account", $"Last used {days:0} days ago, it is deleted after {NzbKing.AccountDays}. {char.ToUpper(why[0]) + why[1..]}. See Search > Engines.", ToolTipIcon.Warning);
        }
    }
}
