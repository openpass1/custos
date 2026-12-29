using System.Diagnostics.CodeAnalysis;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Scheduling;

namespace Custos.Core.Templates;

/// <summary>Bind the verified rules to explicit local choices. Only the service can check actual paths and accounts.</summary>
public static class TemplateRecipient
{
    public static TaskDefinition Bind(TrustedTemplate template, TemplateBindings bindings)
    {
        if (template is null || bindings is null || !Text(bindings.Name) || bindings.Name.Length > 200)
        {
            throw new TemplateException("invalid_bindings");
        }
        var rules = template.Definition;
        bool mixed = rules.Consistency == "quiesce";
        if (mixed && !bindings.QuiesceConfirmed)
        {
            throw new TemplateException("quiesce_required");
        }
        if (!bindings.GlobalRolesConfirmed && rules.Databases.Any(db => DbEngines.IsSqlDump(db.Engine)))
        {
            throw new TemplateException("global_roles_required");
        }
        if (bindings.Destinations is not { Count: > 0 })
        {
            throw new TemplateException("invalid_destination");
        }

        var sources = Slots(bindings.Sources, rules.Sources.Count, item => item.Slot);
        var databases = Slots(bindings.Databases, rules.Databases.Count, item => item.Slot);
        var destinations = bindings.Destinations.ConvertAll(Destination);
        CheckRemoteTargets(destinations);
        var filters = rules.Filters;
        var task = new TaskDefinition
        {
            Name = bindings.Name,
            Enabled = false,
            BackupType = BackupTypes.Full,
            Destinations = destinations,
            Schedule = Schedule(bindings.Schedule, mixed),
            Vss = new() { Enabled = false },
            Copy = new() { PreserveAcl = false },
            Retention = new() { Mode = RetentionModes.None },
            Verify = new() { EveryRuns = 1 },
            Archive = new() { Format = destinations.Any(d => DestinationKinds.IsCloudDrive(d.Kind)) ? ArchiveFormats.Zip : ArchiveFormats.None },
            // FileFilter accepts forward slashes. Preserve the signed masks, including explicitly empty lists.
            Filters = new()
            {
                Include = [.. filters.Include], Exclude = [.. filters.Exclude], ExcludeDirs = [.. filters.ExcludeDirs],
                SkipHidden = filters.SkipHidden, SkipSystem = filters.SkipSystem, SkipTemp = filters.SkipTemp,
            },
        };
        foreach (var source in rules.Sources)
        {
            task.Sources.Add(Source(source, sources.GetValueOrDefault(source.Slot) ?? throw new TemplateException("invalid_slot")));
        }
        foreach (var database in rules.Databases)
        {
            var binding = databases.GetValueOrDefault(database.Slot) ?? throw new TemplateException("invalid_slot");
            task.DbServers.Add(Database(database.Engine, binding.Server));
        }
        return task;
    }

    private static Dictionary<string, T> Slots<T>(List<T> items, int count, Func<T, string> key) where T : class
    {
        if (items is null || items.Count != count)
        {
            throw new TemplateException("invalid_slot");
        }
        var slots = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is null || key(item) is not { Length: > 0 } slot || !slots.TryAdd(slot, item))
            {
                throw new TemplateException("invalid_slot");
            }
        }
        return slots;
    }

    private static TaskSource Source(TemplateSource source, TemplateFileBinding binding)
    {
        bool unc = Share(binding.Path);
        if (unc ? source.Kind != SourceKinds.Folder || !Optional(binding.CredentialId)
            : !Local(binding.Path) || binding.CredentialId is not null)
        {
            throw new TemplateException("invalid_source");
        }
        return new TaskSource
        {
            Path = binding.Path, Kind = unc ? SourceKinds.Unc : source.Kind,
            Recursive = source.Recursive, CredentialId = binding.CredentialId,
        };
    }

    private static TaskDatabaseServer Database(string engine, TaskDatabaseServer db)
    {
        if (db is null || db.Engine != engine || db.ExtensionData is not null || db.WorkspaceInstanceId is not null
            || db.DataDir is not null || db.Exclude is not { Count: 0 } || db.Include is null
            || !Optional(db.CredentialId) || !Selection(db) || !Connection(db) || DbProviderSettings.Problem(db) is not null)
        {
            throw new TemplateException("invalid_database");
        }
        return new TaskDatabaseServer
        {
            Engine = engine, Host = db.Host, Port = db.Port, BinDir = db.BinDir, CredentialId = db.CredentialId,
            DatabasePath = db.DatabasePath, BackupDirectory = db.BackupDirectory,
            DirectoryObject = db.DirectoryObject, ServiceName = db.ServiceName,
            AllDatabases = db.AllDatabases, Include = [.. db.Include],
        };
    }

    private static bool Selection(TaskDatabaseServer db)
    {
        // For SQLite and Firebird the provider addresses one database by file or server alias.
        if (DbEngines.IsSingleDatabase(db.Engine))
        {
            return db.AllDatabases && db.Include.Count == 0 && Text(db.DatabasePath)
                && (db.Engine == DbEngines.Sqlite ? Local(db.DatabasePath) : FirebirdPath(db.DatabasePath));
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return db.DatabasePath is null && !db.AllDatabases && db.Include.Count > 0
            && db.Include.All(name => Text(name) && !name.Any(c => c is '*' or '?')
                && !(DbEngines.IsSqlDump(db.Engine) && name.StartsWith('-')) && seen.Add(name));
    }

    // The Firebird server may have a different OS. Accept an alias or either absolute path syntax.
    private static bool FirebirdPath(string path)
    {
        string normalized = path.Replace('\\', '/');
        bool drive = normalized.Length >= 3 && char.IsAsciiLetter(normalized[0]) && normalized[1..3] == ":/";
        return Literal(normalized) && !normalized.StartsWith("//", StringComparison.Ordinal) && !normalized.EndsWith('/')
            && !normalized.AsSpan(drive ? 2 : 0).Contains(':')
            && (drive || normalized.StartsWith('/') || !normalized.Contains('/', StringComparison.Ordinal));
    }

    private static bool Connection(TaskDatabaseServer db)
    {
        if (db.Engine is DbEngines.SqlServer or DbEngines.Oracle ? !Local(db.BackupDirectory) : db.BackupDirectory is not null)
        {
            return false;
        }
        if (db.Engine == DbEngines.Oracle ? !Text(db.DirectoryObject) || !Text(db.ServiceName)
            : db.DirectoryObject is not null || db.ServiceName is not null)
        {
            return false;
        }
        if (db.Engine == DbEngines.Sqlite)
        {
            return db.CredentialId is null && db.BinDir == string.Empty && db.Host == "127.0.0.1" && db.Port is null;
        }
        if (!Local(db.BinDir) || !Host(db.Host) || db.Port is < 1 or > 65535)
        {
            return false;
        }
        if (db.CredentialId is not null || db.Engine is DbEngines.SqlServer or DbEngines.MongoDb)
        {
            return true;
        }
        // The Linux service can use local socket authentication for these endpoints.
        return CustosEdition.IsLinux && DbEngines.IsSqlDump(db.Engine)
            && (db.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || db.Host is "127.0.0.1" or "::1" or "[::1]")
            && (db.Engine == DbEngines.PostgreSql || db.Port is null || db.Port == DbEngines.DefaultPort(db.Engine));
    }

    private static ScheduleOptions Schedule(ScheduleOptions schedule, bool mixed)
    {
        if (schedule is null || schedule.ExtensionData is not null || schedule.Times is null
            || schedule.DaysOfWeek is null || schedule.DaysOfMonth is null
            || (mixed && (schedule.Type != ScheduleTypes.Manual || schedule.CatchUp))
            || schedule.Times.Any(t => ScheduleCalculator.ParseTime(t) is null)
            || schedule.DaysOfWeek.Any(d => d is < 1 or > 7)
            || schedule.DaysOfMonth.Any(d => d is not (-1 or (>= 1 and <= 31)))
            || (schedule.Type != ScheduleTypes.Manual && !ScheduleCalculator.HasSlots(schedule)))
        {
            throw new TemplateException("invalid_schedule");
        }
        return new ScheduleOptions
        {
            Type = schedule.Type, CatchUp = schedule.CatchUp, IntervalMinutes = schedule.IntervalMinutes,
            Times = [.. schedule.Times], DaysOfWeek = [.. schedule.DaysOfWeek], DaysOfMonth = [.. schedule.DaysOfMonth],
        };
    }

    private static TaskDestination Destination(TaskDestination d)
    {
        if (d is null || d.ExtensionData is not null || !DestinationKinds.IsSupported(d.Kind)
            || !Optional(d.CredentialId) || (d.CredentialId is not null && DestinationKinds.CredentialKind(d.Kind) is null)
            || d.Port is < 1 or > 65535 || d.SpeedLimitKbps < 0 || !Optional(d.ServerFingerprint)
            || !ValidTarget(d) || !ValidLimits(d) || DestinationStores.Problem(d) is not null)
        {
            throw new TemplateException("invalid_destination");
        }
        return new TaskDestination
        {
            Kind = d.Kind, Path = d.Path, UsbLabel = d.UsbLabel, Host = d.Host, Port = d.Port,
            Endpoint = d.Endpoint, Bucket = d.Bucket, Region = d.Region, CredentialId = d.CredentialId,
            DisconnectAfter = d.DisconnectAfter, SpeedLimitKbps = d.SpeedLimitKbps,
            ObjectLockDays = d.ObjectLockDays, ObjectLockMode = d.ObjectLockMode,
            WormDays = d.WormDays, WormLockHours = d.WormLockHours, PartMb = d.PartMb,
            ServerFingerprint = d.ServerFingerprint,
        };
    }

    private static void CheckRemoteTargets(List<TaskDestination> destinations)
    {
        // Distinct IDs do not make two copies independent. Normalize default ports and folder
        // separators just like the store. A bucket has one namespace across credentials.
        var seen = new HashSet<(string Kind, string Location, string? Endpoint, string? Account)>();
        foreach (var target in destinations)
        {
            if (DestinationKinds.IsFileSystem(target.Kind))
            {
                continue; // Resolved together with USB volume labels by the service.
            }
            string location = DestinationStores.Label(target);
            int scheme = location.IndexOf("://", StringComparison.Ordinal);
            if (scheme > 0)
            {
                int slash = location.IndexOf('/', scheme + 3);
                location = slash < 0 ? location.ToUpperInvariant()
                    : location[..slash].ToUpperInvariant() + location[slash..];
            }
            string? account = target.Kind == DestinationKinds.S3 ? null : target.CredentialId?.ToUpperInvariant();
            string? endpoint = target.Endpoint;
            if (endpoint is not null)
            {
                string address = endpoint.Contains("://", StringComparison.Ordinal) ? endpoint : "https://" + endpoint;
                endpoint = new Uri(address, UriKind.Absolute).AbsoluteUri.TrimEnd('/');
            }
            if (!seen.Add((target.Kind, location.TrimEnd('/'), endpoint, account)))
            {
                throw new TemplateException("invalid_destination");
            }
        }
    }

    private static bool ValidTarget(TaskDestination d)
    {
        if (d.ServerFingerprint is not null && (d.Kind == DestinationKinds.Ftp
            || d.Kind == DestinationKinds.WebDav && WebDavStore.TryServer(d.Host, d.Port, out var server, out _) && server.Scheme == "http"
            || d.Kind == DestinationKinds.S3 && d.Endpoint?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true))
        {
            return false; // Never imply that a fingerprint protects a cleartext connection.
        }
        if (d.Path is null || (d.Kind != DestinationKinds.Usb && d.UsbLabel is not null)
            || (d.Kind != DestinationKinds.S3 && (d.Endpoint is not null || d.Region is not null || d.Bucket is not null))
            || (d.Kind is not (DestinationKinds.Ftp or DestinationKinds.Ftps or DestinationKinds.Sftp or DestinationKinds.WebDav)
                && (d.Host is not null || d.Port is not null))
            || ((DestinationKinds.IsFileSystem(d.Kind) || DestinationKinds.IsCloudDrive(d.Kind)) && d.ServerFingerprint is not null))
        {
            return false;
        }
        if (d.Kind == DestinationKinds.Local)
        {
            return Local(d.Path);
        }
        if (d.Kind == DestinationKinds.Unc)
        {
            return Share(d.Path);
        }
        if (d.Path.Length > 0 && (!Text(d.Path) || !Literal(d.Path)))
        {
            return false;
        }
        return d.Kind switch
        {
            DestinationKinds.Usb => Text(d.UsbLabel) && !d.Path.StartsWith('/') && !d.Path.StartsWith('\\')
                && !d.Path.Contains(':', StringComparison.Ordinal),
            DestinationKinds.Ftp or DestinationKinds.Ftps => Host(d.Host),
            DestinationKinds.Sftp => Host(d.Host) && d.ServerFingerprint is not null,
            DestinationKinds.WebDav => Address(d.Host),
            DestinationKinds.S3 => Text(d.Bucket) && Optional(d.Region) && (d.Endpoint is null || Address(d.Endpoint)),
            _ => DestinationKinds.IsCloudDrive(d.Kind),
        };
    }

    private static bool ValidLimits(TaskDestination d) =>
        d.PartMb is >= 0 and <= 1_000_000 && (d.PartMb == 0 || DestinationKinds.IsCloudDrive(d.Kind))
        && d.WormDays is >= 0 and <= 36500 && (d.WormDays == 0 || DestinationKinds.IsFileSystem(d.Kind))
        && d.WormLockHours is >= 0 and <= WormSettings.MaxLockHours && (d.WormLockHours == 0 || d.WormDays > 0)
        && d.ObjectLockDays is >= 0 and <= 36500 && (d.ObjectLockDays == 0 || d.Kind == DestinationKinds.S3)
        && (d.ObjectLockMode is null || (d.ObjectLockDays > 0 && d.ObjectLockMode is ObjectLockModes.Governance or ObjectLockModes.Compliance));

    private static bool Text([NotNullWhen(true)] string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Trim() == text && !text.Any(char.IsControl);

    private static bool Optional(string? text) => text is null || Text(text);

    private static bool Host(string? host) =>
        Text(host) && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    private static bool Address(string? host) =>
        Text(host) && Uri.TryCreate(host.Contains("://", StringComparison.Ordinal) ? host : "https://" + host,
            UriKind.Absolute, out var address) && address.Scheme is "http" or "https"
        && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0;

    private static bool Local(string? path) =>
        TemplatePaths.IsLocal(path) && Text(path) && !path.StartsWith("//", StringComparison.Ordinal) && Literal(path);

    private static bool Share(string? path)
    {
        if (!Text(path) || !BackupEngine.IsNetworkPath(path) || !Literal(path))
        {
            return false;
        }
        string[] parts = path[2..].Replace('\\', '/').TrimEnd('/').Split('/');
        return parts.Length >= 2 && Host(parts[0]) && Text(parts[1]) && parts.Skip(1).All(FilePathLimits.IsWindowsCompatibleName);
    }

    private static bool Literal(string path) =>
        !PathVariables.HasVariables(path) && !path.Any(c => c is '*' or '?' or '%')
        && !path.Replace('\\', '/').Split('/').Any(part => part is "." or ".." or "~"
            || part.EndsWith('.') || part.EndsWith(' ') || part.TrimEnd('$').Contains('$', StringComparison.Ordinal));
}
