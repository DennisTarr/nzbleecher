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
    public string LinkPattern { get; set; } = "";
    public string NzbAddress { get; set; } = "";
    [JsonIgnore] public string TestResult { get; set; } = "";
    [JsonIgnore] public string Key { get => AppSettings.Unprotect(KeyProtected); set => KeyProtected = value.Length > 0 ? AppSettings.Protect(value) : null; }

    public static EngineEntry From(SearchEngine e, bool enabled) => new() { Name = e.Name, Kind = e.Kind, Address = e.Address, LinkPattern = e.LinkPattern, NzbAddress = e.NzbAddress, Enabled = enabled };
    public SearchEngine ToEngine() => new(Name, Kind, Address, Key, LinkPattern, NzbAddress);
}
