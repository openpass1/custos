namespace Custos.Core.Model;

// String values of the task object (appendix A.9 of docs/protocol.md). They are kept as strings rather than enums so
// that a value written by a newer version survives a round trip through an older one.

/// <summary>Values of <see cref="TaskDefinition.BackupType"/> and of the backup type of a run.</summary>
public static class BackupTypes
{
    public const string Full = "full";
    public const string Incremental = "incremental";
    public const string Differential = "differential";
    public const string Mirror = "mirror";
}

/// <summary>Values of <see cref="TaskDefinition.MirrorMode"/>.</summary>
public static class MirrorModes
{
    public const string Exact = "exact";
    public const string Safe = "safe";
}

/// <summary>Values of <see cref="TaskSource.Kind"/>.</summary>
public static class SourceKinds
{
    public const string Folder = "folder";
    public const string File = "file";
    public const string Unc = "unc";

    /// <summary>A Linux server, read through custos-helper over SSH (CUSTOS-remote-pull.md).</summary>
    public const string Ssh = "ssh";
}

/// <summary>Values of <see cref="TaskSource.Preset"/>: what the wizard offers to take from a Linux server.</summary>
public static class RemotePresets
{
    /// <summary>ispmanager: the sites only (the default).</summary>
    public const string IspmanagerSites = "ispmanager_sites";

    /// <summary>ispmanager: the sites and the panel.</summary>
    public const string IspmanagerFull = "ispmanager_full";

    /// <summary>A Linux server without a panel.</summary>
    public const string Linux = "linux";

    /// <summary>The lists changed by hand.</summary>
    public const string Custom = "custom";
}

/// <summary>Values of <see cref="TaskDestination.Kind"/>.</summary>
public static class DestinationKinds
{
    public const string Local = "local";
    public const string Unc = "unc";
    public const string Usb = "usb";
    public const string Ftp = "ftp";
    public const string Ftps = "ftps";
    public const string Sftp = "sftp";
    public const string S3 = "s3";
    public const string WebDav = "webdav";
    public const string GDrive = "gdrive";
    public const string YaDisk = "yadisk";
    public const string Dropbox = "dropbox";

    /// <summary>Kinds this version can write to (the legacy edition has no cloud drives, <see cref="CustosEdition"/>).</summary>
    public static bool IsSupported(string kind) =>
        kind is Local or Unc or Usb or Ftp or Ftps or Sftp or S3 or WebDav or GDrive or YaDisk or Dropbox && CustosEdition.Supports(kind);

    /// <summary>A cloud drive of a personal account (section 6.3, «Облачные диски»): Google Drive, Yandex Disk, Dropbox.</summary>
    public static bool IsCloudDrive(string? kind) => kind is GDrive or YaDisk or Dropbox;

    /// <summary>A folder of this computer, of a share or of a USB disk; the others are servers (stage 4).</summary>
    public static bool IsFileSystem(string kind) => kind is Local or Unc or Usb;

    /// <summary>The kind of credential a destination of this kind logs in with; null if it needs none.</summary>
    public static string? CredentialKind(string kind) => kind switch
    {
        Unc => CredentialKinds.Windows,
        Ftp or Ftps => CredentialKinds.Ftp,
        Sftp => CredentialKinds.Sftp,
        S3 => CredentialKinds.S3,
        WebDav => CredentialKinds.WebDav,
        GDrive => CredentialKinds.GDrive,
        YaDisk => CredentialKinds.YaDisk,
        Dropbox => CredentialKinds.Dropbox,
        _ => null,
    };

    /// <summary>Kinds that let a writer go back in the file, which 7z needs to finish its header (section 6.5).</summary>
    public static bool CanSeek(string kind) => kind is Local or Unc or Usb or Sftp;

    /// <summary>
    /// The folder of a <see cref="Usb"/> destination relative to the root of the disk. A drive letter typed by mistake
    /// is dropped: the disk is found by its label, and writing to "E:\..." would go to whatever disk has that letter.
    /// </summary>
    public static string UsbFolder(string? path)
    {
        string folder = (path ?? string.Empty).Trim();
        if (folder.Length >= 2 && folder[1] == ':' && char.IsAsciiLetter(folder[0]))
        {
            folder = folder[2..];
        }

        return folder.Trim('\\', '/');
    }
}

/// <summary>Values of <see cref="ArchiveOptions.Format"/>.</summary>
public static class ArchiveFormats
{
    public const string None = "none";
    public const string Zip = "zip";
    public const string SevenZip = "7z";
}

/// <summary>Values of <see cref="RetentionOptions.Mode"/>.</summary>
public static class RetentionModes
{
    public const string None = "none";
    public const string Count = "count";
    public const string Age = "age";
    public const string Gfs = "gfs";
}

/// <summary>Values of <see cref="ScheduleOptions.Type"/>.</summary>
public static class ScheduleTypes
{
    public const string Daily = "daily";
    public const string Weekly = "weekly";
    public const string Monthly = "monthly";
    public const string Interval = "interval";
    public const string Manual = "manual";
}

/// <summary>Values of <see cref="VssOptions.OnFailure"/>.</summary>
public static class VssFailureActions
{
    public const string Abort = "abort";
    public const string Continue = "continue";
}

/// <summary>Values of <see cref="TaskDefinition.LogLevel"/> and <see cref="AgentSettings.DefaultLogLevel"/>.</summary>
public static class LogLevels
{
    public const string Inherit = "inherit";

    /// <summary>"Итоги и ошибки": totals, warnings and errors.</summary>
    public const string Summary = "summary";

    /// <summary>"Каждый файл": also every copied file.</summary>
    public const string Files = "files";
}

/// <summary>Values of <see cref="AgentSettings.TrayMode"/>: what ordinary users get of the interface (section 4).
/// Administrators always get <see cref="Full"/>.</summary>
public static class TrayModes
{
    /// <summary>The whole interface; what may be changed still depends on the rights.</summary>
    public const string Full = "full";

    /// <summary>Only the tray icon with the state and a window that shows the state.</summary>
    public const string Status = "status";

    /// <summary>No tray icon.</summary>
    public const string Hidden = "hidden";

    public static bool IsKnown(string? mode) => mode is Full or Status or Hidden;
}

/// <summary>Values of <see cref="AgentSettings.Theme"/>.</summary>
public static class Themes
{
    /// <summary>As the apps of Windows: light or dark (the default).</summary>
    public const string Auto = "auto";

    public const string Light = "light";

    public const string Dark = "dark";

    public static bool IsKnown(string? theme) => theme is Auto or Light or Dark;
}

/// <summary>Values of <see cref="TaskEvent.Kind"/>.</summary>
public static class TaskEventKinds
{
    public const string Run = "run";
    public const string ServiceStop = "service_stop";
    public const string ServiceStart = "service_start";
}

/// <summary>Values of <see cref="TaskEvents.After"/>.</summary>
public static class AfterActions
{
    public const string None = "none";
    public const string Shutdown = "shutdown";
    public const string Restart = "restart";
    public const string Sleep = "sleep";
    public const string Hibernate = "hibernate";
}

/// <summary>How a run was started (A.5).</summary>
public static class RunTriggers
{
    public const string Schedule = "schedule";
    public const string CatchUp = "catch_up";
    public const string Manual = "manual";
    public const string Remote = "remote";
}

/// <summary>Result of a run (A.5, A.12).</summary>
public static class RunStatuses
{
    public const string Success = "success";
    public const string Warning = "warning";
    public const string Error = "error";
    public const string Aborted = "aborted";

    /// <summary>A run that counts as a backup: its set is complete, at most some files were skipped.</summary>
    public static bool IsSuccessful(string? status) => status is Success or Warning;
}

/// <summary>Values of <see cref="TaskDestination.ObjectLockMode"/> (section 6.3).</summary>
public static class ObjectLockModes
{
    /// <summary>An account with the permission s3:BypassGovernanceRetention can still delete; the agent's must not have it.</summary>
    public const string Governance = "governance";

    /// <summary>Nobody can delete before the time, the owner of the bucket included.</summary>
    public const string Compliance = "compliance";

    public static bool IsKnown(string? mode) => mode is null or Governance or Compliance;
}

/// <summary>
/// WORM of a folder, a share or a USB disk as its destination states it (section 6.3): the storage locks a file
/// <see cref="LockHours"/> hours after it is written, and then nobody can change, rename or delete it for
/// <see cref="Days"/> days. After that it can be deleted (Asustor: only deleted, never changed).
/// </summary>
public sealed record WormSettings(int Days, int LockHours)
{
    /// <summary>The longest delay before the lock (Asustor: 7 days).</summary>
    public const int MaxLockHours = 168;

    /// <summary>Added to every time worked out here: the clocks of the storage and of this computer may differ.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromHours(1);

    /// <summary>The WORM of a destination; null where it has none.</summary>
    public static WormSettings? Of(TaskDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return DestinationKinds.IsFileSystem(destination.Kind) && destination.WormDays > 0
            ? new WormSettings(destination.WormDays, Math.Clamp(destination.WormLockHours, 0, MaxLockHours))
            : null;
    }

    /// <summary>How long after it is written a file is surely locked (a deletion tried later proves the lock).</summary>
    public TimeSpan LockedAfter => TimeSpan.FromHours(LockHours) + Margin;

    /// <summary>How long after it is written a file can surely be deleted again.</summary>
    public TimeSpan Protection => TimeSpan.FromHours(LockHours) + TimeSpan.FromDays(Days) + Margin;
}

/// <summary>Values of <see cref="Credential.Kind"/>.</summary>
public static class CredentialKinds
{
    public const string Windows = "windows";
    public const string Ftp = "ftp";
    public const string Sftp = "sftp";
    public const string S3 = "s3";
    public const string WebDav = "webdav";
    public const string ArchivePassword = "archive_password";

    /// <summary>Login and password of a database server (section 6.2); the password may be empty.</summary>
    public const string Db = "db";

    /// <summary>An Ed25519 key the agent made for a Linux server; the private part never leaves the agent.</summary>
    public const string SshKey = "ssh_key";

    /// <summary>Accounts of cloud drives (section 6.3): connected through the browser on this computer only, the
    /// secret is the OAuth refresh token.</summary>
    public const string GDrive = "gdrive";
    public const string YaDisk = "yadisk";
    public const string Dropbox = "dropbox";

    /// <summary>Kinds whose secret only this computer makes; the server may refer to them, never send or replace them.</summary>
    public static bool IsMadeHere(string? kind) => kind is SshKey or GDrive or YaDisk or Dropbox;

    /// <summary>An account of a cloud drive.</summary>
    public static bool IsCloud(string? kind) => kind is GDrive or YaDisk or Dropbox;
}

/// <summary>Values of <see cref="TaskDatabaseServer.Engine"/>.</summary>
public static class DbEngines
{
    public const string MySql = "mysql";
    public const string MariaDb = "mariadb";
    public const string PostgreSql = "postgresql";

    public const string SqlServer = "mssql";
    public const string Sqlite = "sqlite";
    public const string Firebird = "firebird";
    public const string Oracle = "oracle";
    public const string MongoDb = "mongodb";

    public static IReadOnlyList<string> LocalEngines { get; } =
    [
        MySql, MariaDb, PostgreSql,
#if !CUSTOS_LEGACY
        SqlServer, Sqlite, Firebird, Oracle, MongoDb,
#endif
    ];

    public static bool IsKnown(string? engine) => LocalEngines.Contains(engine, StringComparer.Ordinal);

    // Only the original three text dump formats are understood by custos-helper.
    public static bool IsSqlDump(string? engine) => engine is MySql or MariaDb or PostgreSql;

    public static bool IsBinary(string? engine) => engine is SqlServer or Sqlite or Firebird or Oracle or MongoDb;

    public static bool IsSingleDatabase(string? engine) => engine is Sqlite or Firebird;

    public static string Address(TaskDatabaseServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (server.Engine == Sqlite)
        {
            return server.DatabasePath ?? string.Empty;
        }

        string host = server.Host;
        if (host.Contains('@', StringComparison.Ordinal) || host.Contains("://", StringComparison.Ordinal) || host.Any(char.IsControl))
        {
            return "…";
        }
        if (host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('['))
        {
            host = "[" + host + "]";
        }
        string endpoint = string.Concat(host, ":", (server.Port ?? DefaultPort(server.Engine)).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return server.Engine switch
        {
            Oracle => endpoint + "/" + server.ServiceName,
            Firebird => endpoint + " · " + server.DatabasePath,
            _ => endpoint,
        };
    }

    /// <summary>MySQL and MariaDB share their programs and their behaviour.</summary>
    public static bool IsMySqlFamily(string? engine) => engine is MySql or MariaDb;

    public static int DefaultPort(string? engine) => engine switch
    {
        PostgreSql => 5432,
        SqlServer => 1433,
        MongoDb => 27017,
        Oracle => 1521,
        Firebird => 3050,
        Sqlite => 0,
        _ => 3306,
    };

    /// <summary>The name for people: MySQL, MariaDB, PostgreSQL.</summary>
    public static string Title(string? engine) => engine switch
    {
        MySql => "MySQL",
        MariaDb => "MariaDB",
        PostgreSql => "PostgreSQL",
        SqlServer => "Microsoft SQL Server",
        Sqlite => "SQLite",
        Oracle => "Oracle Database",
        Firebird => "Firebird",
        MongoDb => "MongoDB",
        _ => engine ?? "?",
    };
}
