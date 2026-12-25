using NzbLeecher.Core;

namespace NzbLeecher.App;

public enum SearchStage { Waiting, Sites, Headers, Found, NotFound, Cancelled }

/// <summary>One NZB search: all sites at once, then the headers of the chosen servers.</summary>
public sealed class SearchJob(SearchRequest request)
{
    // Header searches use many connections, so only one runs at a time.
    internal static readonly SemaphoreSlim HeaderTurn = new(1);
    internal static readonly HttpClient Http = CreateHttp();
    private readonly List<string> _notes = [];
    private CancellationTokenSource? _stop;

    public SearchRequest Request { get; } = request;
    public SearchStage Stage { get; private set; }
    public string Detail { get; private set; } = "";
    public double Part { get; private set; }
    public DateTime Started { get; private set; } = DateTime.Now;
    public bool Running => Stage < SearchStage.Found;
    public string Notes { get { lock (_notes) return string.Join("; ", _notes); } }

    private static HttpClient CreateHttp()
    {
        var c = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 200 << 20 };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) nzbleecher");
        return c;
    }

    private void Note(string text) { lock (_notes) _notes.Add(text); }
    public void Cancel() => _stop?.Cancel();

    /// <summary>Returns the best acceptable post, or null.</summary>
    public async Task<FoundPost?> RunAsync(AppSettings s, Func<string, int> busyConnections, SpeedMeter meter, CancellationToken appStop)
    {
        using var stop = _stop = CancellationTokenSource.CreateLinkedTokenSource(appStop);
        var ct = stop.Token;
        Started = DateTime.Now;
        Part = 0;
        lock (_notes) _notes.Clear();
        FoundPost? best = null;
        bool Good(FoundPost p) => p.MissingFiles <= s.MaxMissingFiles && p.MissingPercent <= s.MaxMissingPercent;
        void Consider(FoundPost? p)
        {
            if (p is null) return;
            Note($"{p.Source}: {p.Files} files" + (p.MissingFiles > 0 || p.Segments < p.TotalSegments ? $", {p.MissingFiles} files and {p.MissingPercent:0.##} % articles missing" : ""));
            if (Good(p) && (best is null || (p.MissingFiles, p.MissingPercent).CompareTo((best.MissingFiles, best.MissingPercent)) < 0)) best = p;
        }
        try
        {
            Stage = SearchStage.Sites;
            var sites = s.ActiveEngines;
            Detail = string.Join(", ", sites.Select(e => e.Name));
            var search = new SiteSearch(Http);
            var tasks = sites.Select(async engine =>
            {
                string name = engine.Name;
                try { var p = await search.SearchAsync(engine, Request.Header, ct); if (p is null) Note($"{name}: nothing"); return p; }
                catch (Exception e) when (!ct.IsCancellationRequested) { Note($"{name}: {(e is TaskCanceledException ? "no answer" : e.Message)}"); return null; }
            }).ToList();
            while (tasks.Count > 0)
            {   // a complete result ends the wait for slow sites
                var done = await Task.WhenAny(tasks);
                tasks.Remove(done);
                Consider(await done);
                if (best is { MissingFiles: 0 } && best.Segments >= best.TotalSegments) break;
            }

            if (best is null)
            {
                if (s.SearchServers.Count == 0) Note("no server is chosen for the header search");
                foreach (var server in s.SearchServers)
                {
                    Stage = SearchStage.Waiting;
                    Detail = "Waiting for another header search";
                    await HeaderTurn.WaitAsync(ct);
                    try
                    {
                        Stage = SearchStage.Headers;
                        int connections = Math.Max(Math.Min(4, server.SearchConnections), server.SearchConnections - busyConnections(server.Host));
                        HeaderSearch headers = null!;
                        long begun = Environment.TickCount64;
                        headers = new HeaderSearch(server.ToSettings() with { Connections = connections }, meter)
                        {
                            Before = TimeSpan.FromHours(s.SearchHoursBefore), After = TimeSpan.FromHours(s.SearchHoursAfter), FurtherBack = TimeSpan.FromDays(s.SearchDaysBack),
                            MaxMissingFiles = s.MaxMissingFiles, MaxMissingPercent = s.MaxMissingPercent,
                            Progress = (what, part) =>
                            {
                                Part = part;
                                double seconds = (Environment.TickCount64 - begun) / 1000.0;
                                Detail = part > 0 ? $"{server.Host}: {what}, {headers.HeadersRead:N0} of {headers.HeadersInRange:N0} headers, {headers.HeadersRead / Math.Max(1, seconds):N0}/s, {headers.OpenConnections} connections" : $"{server.Host}: {what}";
                            },
                        };
                        var p = await headers.SearchAsync(Request, ct);
                        if (p is null) Note($"{server.Host}: nothing in {headers.HeadersRead:N0} headers"); else Consider(p);
                        if (headers.FailedChunks > 0) Note($"{headers.FailedChunks} blocks could not be read");
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested) { Note($"{server.Host}: {e.Message}"); }
                    finally { HeaderTurn.Release(); }
                    if (best is not null) break;
                }
            }
            Part = 1;
            Stage = best is null ? SearchStage.NotFound : SearchStage.Found;
            Detail = best is null ? "" : $"{best.Source}: {best.Files} files, {Format.Size(best.Bytes)}";
            return best;
        }
        catch (OperationCanceledException) { Stage = SearchStage.Cancelled; Detail = ""; return null; }
        catch (Exception e) { Stage = SearchStage.NotFound; Note(e.Message); Detail = ""; return null; }
        finally { _stop = null; }
    }
}
