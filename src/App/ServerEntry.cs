using System.Text.Json.Serialization;
using NzbLeecher.Core;

namespace NzbLeecher.App;

/// <summary>A news server in the Manager. The list order is the priority: the first active server is the main one.</summary>
public sealed class ServerEntry
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 563;
    public bool UseTls { get; set; } = true;
    public string User { get; set; } = "";
    public string? PasswordProtected { get; set; }
    public int Connections { get; set; } = 12;
    public bool Enabled { get; set; } = true;
    /// <summary>Used for the header search. Not decided yet (null) counts as yes for the first active server.</summary>
    public bool? HeaderSearch { get; set; }
    public int SearchConnections { get; set; } = 20;
    public long BytesReceived { get; set; }

    [JsonIgnore] public string Password { get => AppSettings.Unprotect(PasswordProtected); set => PasswordProtected = AppSettings.Protect(value); }
    [JsonIgnore] public string TestResult { get; set; } = "";

    public ServerSettings ToSettings() => new()
    { Host = Host, Port = Port, UseTls = UseTls, User = User, Password = Password, Connections = Connections };
}
