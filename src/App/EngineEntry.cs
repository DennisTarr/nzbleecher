using System.Text.Json.Serialization;
using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>A search engine in the settings file. The key is stored encrypted.</summary>
public sealed class EngineEntry
{
    public string Name { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))] public EngineKind Kind { get; set; } = EngineKind.Newznab;
    public bool Enabled { get; set; } = true;
    public string Address { get; set; } = "";
    public string? KeyProtected { get; set; }
    /// <summary>For sites with an account, the key is the password then.</summary>
    public string User { get; set; } = "";
    /// <summary>When the site last answered to the account. NZBKing deletes accounts after 30 days without use.</summary>
    public DateTime? LastUsed { get; set; }
    public string LinkPattern { get; set; } = "";
    public string NzbAddress { get; set; } = "";
    [JsonIgnore] public bool HasAccount => User.Length > 0 && KeyProtected is not null;
    /// <summary>What the list of engines shows as long as nothing was tested.</summary>
    [JsonIgnore] public string AccountText => Kind != EngineKind.NzbKing ? "" : !HasAccount ? "Needs a free account, see Edit" : LastUsed is not { } t ? "Account not used yet"
        : $"Account used {((DateTime.Now.Date - t.ToLocalTime().Date).Days is var d && d <= 0 ? "today" : d == 1 ? "yesterday" : $"{d} days ago")}" + (Enabled ? ", kept alive" : ", not kept alive while off");
    [JsonIgnore] public string TestResult { get; set; } = "";
    [JsonIgnore] public string Key { get => AppSettings.Unprotect(KeyProtected); set => KeyProtected = value.Length > 0 ? AppSettings.Protect(value) : null; }

    public static EngineEntry From(SearchEngine e, bool enabled) => new() { Name = e.Name, Kind = e.Kind, Address = e.Address, LinkPattern = e.LinkPattern, NzbAddress = e.NzbAddress, Enabled = enabled };
    public SearchEngine ToEngine() => new(Name, Kind, Address, Key, LinkPattern, NzbAddress) { User = User };
}
