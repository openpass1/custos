using System.Globalization;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>Closed shape shared by database discovery, approval and execution. This does not
/// grant access: the agent must still verify the socket, tools, selection and destination volumes.</summary>
public static class WorkspaceDatabasePolicy
{
    public static bool IsInstanceId(string? id) =>
        id is { Length: 64 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool IsDatabaseName(string engine, string? name)
    {
        if (!DbEngines.IsSqlDump(engine) || name is not { Length: > 0 and <= 64 } || name != name.Trim()
            || name[0] == '-' || name is "." or ".." || !Printable(name) || name.Any(c => c is '/' or '\\' or '=')
            || DbTools.SystemDatabases(engine).Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        return engine == DbEngines.PostgreSql ? !name.Equals("postgres", StringComparison.OrdinalIgnoreCase) && Encoding.UTF8.GetByteCount(name) <= 63
            : !name.Contains('.', StringComparison.Ordinal) && !name.Any(char.IsSurrogate);
    }

    public static bool IsServer(TaskDatabaseServer? server) => server is
    {
        Host: "localhost", Port: >= 1 and <= 65535, CredentialId: null, AllDatabases: false,
        Include.Count: >= 1 and <= 64, Exclude.Count: 0, DataDir: null, DatabasePath: null,
        BackupDirectory: null, DirectoryObject: null, ServiceName: null, ExtensionData: null or { Count: 0 },
        BinDir: { Length: > 1 and <= 4096 } bin,
    }
        && IsInstanceId(server.WorkspaceInstanceId) && CanonicalId(server.Id)
        && DbEngines.IsSqlDump(server.Engine)
        && (server.Engine == DbEngines.PostgreSql || server.Port == DbEngines.DefaultPort(server.Engine))
        && bin[0] == '/' && bin[^1] != '/' && bin.Trim() == bin && !bin.Contains("//", StringComparison.Ordinal) && Printable(bin)
        && !PathVariables.HasVariables(bin) && !bin.Split('/').Any(s => s is "." or "..")
        && server.Include.All(name => IsDatabaseName(server.Engine, name))
        && server.Include.Distinct(StringComparer.Ordinal).Count() == server.Include.Count;

    public static bool IsTask(TaskDefinition? task)
    {
        if (CustosEdition.IsLegacy || task is not
            {
                WorkspaceDatabaseId: { Length: 32 } approval, Application: null, Sources.Count: 0, DbServers: [var server],
                Name: { Length: > 0 and <= 128 }, Comment: "", Priority: 0, LogLevel: LogLevels.Inherit,
                BackupType: BackupTypes.Full, MirrorMode: null, ProfileSid: null,
                Destinations.Count: >= 1 and <= 4, ExtensionData: null or { Count: 0 },
                Layout: { SeparateFolders: true, DeleteEmptyDirs: false, KeepTopDir: true, ShortenIncompatiblePaths: false,
                    NameTemplate: LayoutOptions.DefaultNameTemplate, ExtensionData: null or { Count: 0 } },
                Archive: { Format: ArchiveFormats.Zip or ArchiveFormats.None, Level: 5, Encrypt: false, EncryptNames: false,
                    PasswordCredentialId: null, SplitMb: 0, SevenZipDictionaryBytes: null, SevenZipThreads: null,
                    ExtensionData: null or { Count: 0 } },
                Events: { Pre.Count: 0, Post.Count: 0, After: AfterActions.None, AbortOnPreFailure: true, ExtensionData: null or { Count: 0 } },
                Verify: { EveryRuns: 1, StoredEveryDays: 0, ExtensionData: null or { Count: 0 } },
                Vss: { Enabled: false, OnFailure: VssFailureActions.Abort, ExtensionData: null or { Count: 0 } },
            }
            || !CanonicalId(task.Id) || !Guid.TryParseExact(approval, "N", out var id) || id == Guid.Empty || id.ToString("N") != approval
            || !DefaultOptions(task) || !ApprovedSchedule(task.Schedule)
            || !Printable(task.Name) || string.IsNullOrWhiteSpace(task.Name) || Encoding.UTF8.GetByteCount(task.Name) > 128 || !IsServer(server)
            || ApplicationTargets.FromLocal(task.Destinations) is not { } targets || !targets.Matches(task.Destinations))
        {
            return false;
        }

        // Two selected targets must not put one set inside another target's tree.
        return task.Destinations.All(d => d.SpeedLimitKbps == 0 && CanonicalId(d.Id)
            && Printable(d.Path) && d.Path.Trim() == d.Path && Encoding.UTF8.GetByteCount(d.Path) <= 1024
            && !task.Destinations.Any(other => other.Path.StartsWith(d.Path + "/", StringComparison.Ordinal)));
    }

    // The operator cannot review file filters, copy options, forced full runs or retention rules
    // in the database dialog. Refuse non-default values, including options from unknown versions.
    private static bool DefaultOptions(TaskDefinition task) => task is
    {
        Filters: { Include.Count: 0, Exclude: ["~$*", "*.tmp", "*.log"], ExcludeDirs.Count: 0,
            SkipHidden: false, SkipSystem: true, SkipTemp: true, ExtensionData: null or { Count: 0 } },
        Copy: { PreserveAcl: true, ReadRetries: 1, ExtensionData: null or { Count: 0 } },
        ForceFull: { EveryRuns: 0, Weekday: null, MonthDay: null, ExtensionData: null or { Count: 0 } },
        Retention: { Mode: RetentionModes.None, KeepFull: 12, MaxAgeDays: 0, SafeMirrorDays: 30,
            Gfs: { Daily: 7, Weekly: 4, Monthly: 12, ExtensionData: null or { Count: 0 } }, ExtensionData: null or { Count: 0 } },
    };

    private static bool ApprovedSchedule(ScheduleOptions? schedule) =>
        schedule is { CatchUp: false, IntervalMinutes: 0, DaysOfMonth.Count: 0, DaysOfWeek: [1, 2, 3, 4, 5, 6, 7],
            ExtensionData: null or { Count: 0 } }
        && (schedule is { Type: ScheduleTypes.Manual, Times.Count: 0 }
            || schedule is { Type: ScheduleTypes.Daily, Times: [var time] }
            && TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var slot) && slot.Minute == 0);

    private static bool Printable(string text) => !text.EnumerateRunes().Any(r =>
        r == Rune.ReplacementChar || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format);

    private static bool CanonicalId(string? value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && value == id.ToString("D");
}
