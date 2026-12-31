using System.Text.Json.Serialization;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Ipc;

/// <summary>Local administrator requests. The web transport maps only its own closed subset.</summary>
public sealed class HelperRequest
{
    public string Action { get; set; } = "";
    public string ConnectionId { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Root { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SnapshotScope? Scope { get; set; }
    public string SigningKeySha256 { get; set; } = "";
    public string Release { get; set; } = "2.0.0";
    public bool Offline { get; set; }
    public int ReserveMiB { get; set; } = 1024;
    public int TimeoutSeconds { get; set; } = 1800;
    public string HostKeySha256 { get; set; } = "";
    public TaskDefinition? Task { get; set; }
    public int? BaseRevision { get; set; }
    public string Confirmation { get; set; } = "";
    public string TaskId { get; set; } = "";
    public int KeepFull { get; set; }
    public string RunId { get; set; } = "";
    public bool Confirmed { get; set; }
}

public sealed class HelperResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public List<HelperConnection> Connections { get; set; } = [];
    public HelperConnection? Connection { get; set; }
    public string InstallBlock { get; set; } = "";
    public string HostKeySha256 { get; set; } = "";
    public string Confirmation { get; set; } = "";
    public TaskDefinition? Task { get; set; }
    public HelperReview? Review { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HelperRotation? Rotation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HelperApplication[]? Applications { get; set; }
}

/// <summary>Public fields only. An IPC response or task reference never grants access.</summary>
public sealed class HelperConnection
{
    public string Id { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string User { get; set; } = "";
    public string Root { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SnapshotScope? Scope { get; set; }
    public string CredentialId { get; set; } = "";
    public string HostKeySha256 { get; set; } = "";
    public string Mount { get; set; } = "";
    public string FileSystem { get; set; } = "";
    public bool Confirmed { get; set; }
    public bool ManagedByPanel { get; set; }
    public DateTimeOffset? CheckedUtc { get; set; }

    public TaskSource ToSource() => new()
    {
        Id = Guid.ParseExact(Id, "N").ToString("D"),
        Kind = SourceKinds.Ssh,
        Host = Host,
        Port = Port,
        User = User,
        CredentialId = CredentialId,
        HostKeySha256 = HostKeySha256,
        SnapshotGrantId = Id,
    };

    /// <summary>A separate draft for migration. Only the new permission is used. The old task,
    /// its schedule, destinations and credential references remain independent.</summary>
    public TaskDefinition CreateDraft(string name) => new()
    {
        Name = name,
        Enabled = false,
        Sources = [ToSource()],
        BackupType = BackupTypes.Full,
        Archive = new ArchiveOptions { Format = ArchiveFormats.Zip },
        Retention = new RetentionOptions { Mode = RetentionModes.None },
        Verify = new VerifyOptions { EveryRuns = 1 },
        Filters = new TaskFilters { Exclude = [], SkipSystem = false, SkipTemp = false },
    };
}

public sealed class HelperReview
{
    public int Added { get; set; }
    public int Removed { get; set; }
    public int Changed { get; set; }
    public bool Rollback { get; set; }
    public long PreviousBytes { get; set; }
    public long CurrentBytes { get; set; }
    public List<string> Examples { get; set; } = [];
}

/// <summary>Local review only. No path, authority, or file identity is sent to the client.</summary>
public sealed class HelperRotation
{
    public List<HelperRotationItem> Items { get; set; } = [];
    public string Reason { get; set; } = "";
    public int KeepFull { get; set; }
    public bool CanRemove { get; set; }
}

public sealed class HelperRotationItem
{
    public string RunId { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public long Bytes { get; set; }
    public string Reason { get; set; } = "";
    public bool Candidate { get; set; }
}
