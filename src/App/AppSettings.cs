using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>Settings as JSON. Passwords are stored encrypted for the current Windows user.</summary>
public sealed class AppSettings
{
    public List<ServerEntry> Servers { get; set; } = [];

    // Version 0.2 fields, only read by Migrate.
    public string Host { get; set; } = "";
    public int Port { get; set; } = 563;
    public bool UseTls { get; set; } = true;
    public string User { get; set; } = "";
    public string? ServerPasswordProtected { get; set; }
    public int Connections { get; set; } = 12;
    /// <summary>Optional second server, only asked for articles the main server lacks.</summary>
    public string BackupHost { get; set; } = "";
    public int BackupPort { get; set; } = 563;
    public bool BackupUseTls { get; set; } = true;
    public string BackupUser { get; set; } = "";
    public string? BackupPasswordProtected { get; set; }
    public int BackupConnections { get; set; } = 6;
    public int BottomHeight { get; set; } = 330;
    public string DownloadFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "nzbleecher");
    public bool GroupSubfolder { get; set; }
    public string WatchFolder { get; set; } = "";
    /// <summary>Move the NZB file to the recycle bin when its download is finished.</summary>
    public bool DeleteNzb { get; set; }
    /// <summary>Keep finished downloads in the list until Clear, also after a restart. Otherwise they are forgotten at the next start.</summary>
    public bool KeepHistory { get; set; } = true;
    /// <summary>Clear in the Unpacker tab also deletes the log, finished link searches and the download names in the password list.</summary>
    public bool ClearEverything { get; set; }
    /// <summary>The close button hides the window, the program goes on in the tray. The icon itself is always there.</summary>
    public bool CloseToTray { get; set; }
    public List<SavedSearch> SavedSearches { get; set; } = [];
    public int WatchMinutes { get; set; } = 60;
    /// <summary>DynaSearch may ask NZBIndex and Binsearch by itself. They are free sites that ask automated programs to hold back.</summary>
    public bool WatchFreeSites { get; set; }
    public int WatchHeight { get; set; } = 200;
    public Dictionary<string, int[]> ColumnWidths { get; set; } = [];
    /// <summary>Left, top, width, height of the window, empty before the first close.</summary>
    public int[] WindowBounds { get; set; } = [];
    public bool WindowMaximized { get; set; }
    public bool ConfirmRemove { get; set; } = true;
    public bool StartPaused { get; set; }
    public bool Unpack { get; set; } = true;
    /// <summary>Test the passwords on the first volume and pause the download when none fits.</summary>
    public bool CheckPasswordEarly { get; set; } = true;
    public bool DeleteArchives { get; set; } = true;
    public bool DeletePar2 { get; set; } = true;
    public List<string>? SearchSites { get; set; } // until version 0.6, only read by Migrate
    /// <summary>Null only in old files. An empty list means the user removed all engines.</summary>
    public List<EngineEntry>? SearchEngines { get; set; }
    [JsonIgnore] public List<SearchEngine> ActiveEngines => (SearchEngines ?? []).Where(e => e.Enabled).Select(e => e.ToEngine()).ToList();
    public int SearchHoursBefore { get; set; } = 6;
    public int SearchHoursAfter { get; set; } = 6;
    public long FirstHeaders { get; set; } = 250_000;
    /// <summary>Posts older than this are removed after an update, 0 = keep.</summary>
    public int KeepHeaderDays { get; set; }
    /// <summary>Leave out large articles with random names and no file information.</summary>
    public bool SkipObfuscated { get; set; } = true;
    public int AskAboveMillion { get; set; } = 3;
    public int ManagerWidth { get; set; } = 700;
    public int GroupsWidth { get; set; } = 510;
    /// <summary>Oldest results of the word search in days, 0 = all.</summary>
    public int SearchMaxDays { get; set; }
    public int SearchLinksHeight { get; set; } = 130;
    public int SearchDaysBack { get; set; } = 4;
    public int MaxMissingPercent { get; set; } = 1;
    public int MaxMissingFiles { get; set; } = 1;
    /// <summary>Command that handled nzblnk links before this program took over.</summary>
    public string? OldLinkCommand { get; set; }
    /// <summary>Lists with alternating light and dark rows and column lines.</summary>
    public bool TableView { get; set; }
    /// <summary>The bots at the bottom are grouped by server. Otherwise they are one flat list.</summary>
    public bool GroupBots { get; set; } = true;
    /// <summary>Servers whose bots are shown.</summary>
    public HashSet<string> OpenBotServers { get; set; } = [];
    public int GraphWidth { get; set; } = 200;
    public int MinFreeGb { get; set; } = 5;
    public int LineMbit { get; set; } = 400;
    public int LimitPercent { get; set; } = 100;
    public List<string> ArchivePasswordsProtected { get; set; } = []; // version 0.3 list, only read by Migrate
    public List<ArchivePassword> Passwords { get; set; } = [];
    /// <summary>Forget archive passwords not used for this many days, 0 = keep.</summary>
    public int PasswordDays { get; set; }

    [JsonIgnore] public static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "nzbleecher");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    private readonly object _passwordLock = new();

    /// <summary>All archive passwords in the order they are tried: most recently used first, imported ones that never worked last.</summary>
    public List<ArchivePassword> PasswordList() { lock (_passwordLock) return [.. Passwords.OrderBy(p => p.Untried).ThenByDescending(p => p.LastUsed)]; }

    /// <summary>Adds a password or, when it is known, refreshes its date.</summary>
    public void Remember(string? password, string source)
    {
        if (string.IsNullOrEmpty(password)) return;
        lock (_passwordLock)
        {
            if (Passwords.FirstOrDefault(p => p.Value == password) is { } known) { known.LastUsed = DateTime.Now; known.Untried = false; }
            else Passwords.Add(new() { Protected = Protect(password), Source = source, Added = DateTime.Now, LastUsed = DateTime.Now });
        }
    }

    /// <summary>Adds the passwords that are not known yet and returns their number.</summary>
    public int Import(IEnumerable<string> passwords, string source)
    {
        lock (_passwordLock)
        {
            var known = Passwords.Select(p => p.Value).ToHashSet();
            var now = DateTime.Now; // one time for all keeps the order of the file
            var fresh = passwords.Where(known.Add).Select(p => new ArchivePassword { Protected = Protect(p), Source = source, Added = now, LastUsed = now, Untried = true }).ToList();
            Passwords.AddRange(fresh);
            return fresh.Count;
        }
    }

    public void Forget(IEnumerable<ArchivePassword> passwords) { lock (_passwordLock) foreach (var p in passwords.ToList()) Passwords.Remove(p); }

    /// <summary>Replaces the names of downloads in the password list. The passwords stay.</summary>
    public void ForgetNames()
    {
        lock (_passwordLock)
            foreach (var p in Passwords.Where(p => p.Source is not ("Added by hand" or "Password list") && !p.Source.StartsWith("Imported from "))) p.Source = "Download";
    }

    public int ForgetOld()
    {
        if (PasswordDays <= 0) return 0;
        lock (_passwordLock) return Passwords.RemoveAll(p => p.LastUsed < DateTime.Now.AddDays(-PasswordDays));
    }

    [JsonIgnore] public List<ServerEntry> ActiveServers => Servers.Where(s => s.Enabled && s.Host.Length > 0).ToList();

    [JsonIgnore] public List<ServerEntry> SearchServers => ActiveServers.Where((s, i) => s.HeaderSearch ?? i == 0).ToList();

    /// <summary>Never empty: without an active server the engine gets one without connections and just waits.</summary>
    public List<ServerSettings> ToServers()
    {
        var list = ActiveServers.Select(s => s.ToSettings()).ToList();
        return list.Count > 0 ? list : [new() { Connections = 0 }];
    }

    /// <summary>Version 0.2 had two fixed servers. They move into the list once, a copy of the old file is kept.</summary>
    private AppSettings Migrate()
    {
        foreach (string old in ArchivePasswordsProtected) Remember(Unprotect(old), "Password list");
        ArchivePasswordsProtected = [];
        SearchEngines ??= SearchEngine.Defaults.Select(d => EngineEntry.From(d,
            SearchSites is null ? d.DefaultEnabled : SearchSites.Contains(d.Name))).ToList();
        SearchSites = null;
        // Until version 0.8.9 NZBKing was a plain web page without an account. The site no longer allows that.
        foreach (var e in SearchEngines.Where(e => e.Kind == EngineKind.WebPage && e.Address.Contains("nzbking.com", StringComparison.OrdinalIgnoreCase)))
            (e.Kind, e.Address, e.LinkPattern, e.NzbAddress, e.Enabled) = (EngineKind.NzbKing, SearchEngine.Defaults.First(d => d.Kind == EngineKind.NzbKing).Address, "", "", false);
        if (Servers.Count > 0 || Host.Length == 0) return this;
        File.Copy(FilePath, FilePath + ".v02.bak", true);
        Servers.Add(new() { Host = Host, Port = Port, UseTls = UseTls, User = User, PasswordProtected = ServerPasswordProtected, Connections = Connections });
        if (BackupHost.Length > 0)
            Servers.Add(new() { Host = BackupHost, Port = BackupPort, UseTls = BackupUseTls, User = BackupUser, PasswordProtected = BackupPasswordProtected, Connections = BackupConnections });
        Host = User = BackupHost = BackupUser = "";
        ServerPasswordProtected = BackupPasswordProtected = null;
        Save();
        return this;
    }

    public static AppSettings Load()
    {
        var s = (File.Exists(FilePath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new() : new()).Migrate();
        FastList.Widths = s.ColumnWidths; // before the first list is created
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        string temp = FilePath + ".new";
        lock (_passwordLock) File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, FilePath, true);
    }

    internal static string Protect(string s) => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
    internal static string Unprotect(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return ""; }
    }
}
