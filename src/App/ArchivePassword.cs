using System.Text.Json.Serialization;

namespace NzbLeecher.App;

public sealed class ArchivePassword
{
    private string? _value;
    public string Protected { get; set; } = "";
    /// <summary>The download it came from.</summary>
    public string Source { get; set; } = "";
    public DateTime Added { get; set; }
    public DateTime LastUsed { get; set; }
    /// <summary>Imported from a file and not yet known to open anything.</summary>
    public bool Untried { get; set; }
    [JsonIgnore] public string Value => _value ??= AppSettings.Unprotect(Protected);
}
