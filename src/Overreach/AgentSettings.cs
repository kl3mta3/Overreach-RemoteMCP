using System.Text.Json;
using System.Text.Json.Serialization;
namespace Overreach;
public enum AccessLevel { None, Read, Write, Full }
public sealed record FolderRule(string Path, AccessLevel Access);
public class Capabilities
{
    public bool EnableSystemInfo { get; set; } = true;
    public bool EnableProcesses { get; set; } = true;
    public bool EnableServiceStatus { get; set; } = true;
    public bool EnableShell { get; set; }
    public bool EnableServiceControl { get; set; }
    public bool EnableAgents { get; set; }   // dispatch tasks to Claude Code / Codex / local agent CLIs
    public bool EnableInstall { get; set; }  // install the supported agent CLIs via npm / winget
}
public sealed class AgentSettings : Capabilities
{
    public int Port { get; set; } = 8765;
    public List<FolderRule> Folders { get; set; } = [];
    public bool CloseToTray { get; set; } = true;
    public bool AutoStartServer { get; set; }
    [JsonIgnore] public string[] AllowedRoots => Folders.Where(f => f.Access > AccessLevel.None).Select(f => f.Path).ToArray();
    [JsonIgnore] public bool EnableWrites => Folders.Any(f => f.Access >= AccessLevel.Write);
    [JsonIgnore] public bool EnableDeletes => Folders.Any(f => f.Access >= AccessLevel.Full);
    public int MaxReadBytes { get; set; } = 1024 * 1024;
    public int MaxWriteBytes { get; set; } = 1024 * 1024;
    public int ShellTimeoutSeconds { get; set; } = 20;
    public int MaxConcurrentJobs { get; set; } = 8;
    public int JobTimeoutSeconds { get; set; } = 1800;
    public string? LocalAgentCommand { get; set; } // PowerShell for the "local" agent; task text is in $env:OVERREACH_PROMPT
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
}
/// <summary>Per-connection handle that records mutating tool actions to the persistent audit log.</summary>
public sealed class AuditLog(AppStore store, string connectionId)
{
    public string ConnectionId => connectionId;
    public void Record(string action) => store.Audit(connectionId, action);
}
public sealed class Connection : Capabilities
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string? TokenHash { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public List<FolderRule> Folders { get; set; } = [];
}
