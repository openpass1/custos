using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>A folder with the client programs of a database server, found on this computer.</summary>
/// <param name="Engine">One of <see cref="DbEngines"/>.</param>
/// <param name="BinDir">The folder that holds the programs.</param>
/// <param name="Version">From the programs or the folder name ("8.0", "16"); null when neither tells.</param>
public sealed record DbBinFolder(string Engine, string BinDir, string? Version);

/// <summary>
/// Looks for the client programs of supported database servers in the usual places: the folders of development
/// panels (OSPanel, Open Server, Laragon, XAMPP, WAMP) and of the installers (<c>Program Files\MySQL\…</c>,
/// <c>MariaDB 11.4</c>, <c>PostgreSQL\17</c>). Only folder names are read and nothing is started: the service runs
/// this as SYSTEM. The running servers are found by the service (processes and listening ports).
/// </summary>
public static partial class DbServerFinder
{
    /// <summary>Server processes shared by Find on all three platforms. SQLite has no server and
    /// Oracle Net listeners may be shared or external. Neither identifies a running database.</summary>
    public static IReadOnlyList<(string Process, string Engine)> ServerProcesses { get; } =
    [
        ("mysqld", DbEngines.MySql),
        ("mariadbd", DbEngines.MariaDb),
        ("postgres", DbEngines.PostgreSql),
#if !CUSTOS_LEGACY
        ("sqlservr", DbEngines.SqlServer),
        ("mongod", DbEngines.MongoDb),
        ("firebird", DbEngines.Firebird),
        ("fbserver", DbEngines.Firebird),
        ("fb_inet_server", DbEngines.Firebird),
        ("fb_smp_server", DbEngines.Firebird),
#endif
    ];

    /// <summary>How deep under a panel or server folder the programs may lie (Laragon: bin\mysql\mysql-8.0\bin).</summary>
    public const int PanelDepth = 4;

    /// <summary>Folders below a root where panels and servers are looked for (C:\OSPanel, D:\Programs\OSPanel).</summary>
    public const int RootDepth = 2;

    // Folders that hold data, sites or logs rather than programs; there can be very many of them.
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    {
        "data", "userdata", "home", "domains", "www", "htdocs", "projects", "logs", "log", "temp", "tmp", "backup",
        "backups", "node_modules", ".git", "share", "include", "lib", "doc", "docs", "symbols", "addons", "config",
        "pgAdmin 4", "StackBuilder", "Windows", "$Recycle.Bin", "System Volume Information", "Users",
    };

    /// <summary>The folders with database programs under <paramref name="roots"/> (drives, Program Files).</summary>
    public static List<DbBinFolder> Scan(IEnumerable<string> roots, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var found = new List<DbBinFolder>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (string folder in Interesting(root, RootDepth, cancellationToken))
            {
                // Microsoft SQL Server\Client SDK\ODBC\170\Tools\Binn is one level deeper than a panel.
                int depth = Path.GetFileName(folder).Equals("Microsoft SQL Server", StringComparison.OrdinalIgnoreCase)
                    ? PanelDepth + 1 : PanelDepth;
                Search(folder, depth, found, seen, cancellationToken);
            }
        }

        return found;
    }

    /// <summary>Prefer an observed default port or one unambiguous alternative. Skip SQL Server's
    /// usual dedicated administrator connection. For the original engines the lowest port
    /// remains the default (MySQL also listens on 33060 for the X protocol).</summary>
    public static (string Host, int Port)? Listener(string engine, IEnumerable<(string Host, int Port)> sockets)
    {
        ArgumentNullException.ThrowIfNull(sockets);
        (string Host, int Port)? best = null;
        bool ambiguous = false;
        foreach (var socket in sockets)
        {
            if (DbEngines.IsBinary(engine))
            {
                if (socket.Port == DbEngines.DefaultPort(engine))
                {
                    return socket;
                }

                if (engine == DbEngines.SqlServer && socket.Port == 1434)
                {
                    continue;
                }

                ambiguous |= best is { } known && socket.Port != known.Port;
            }

            if (best is null || socket.Port < best.Value.Port)
            {
                best = socket;
            }
        }

        return ambiguous ? null : best;
    }

    /// <summary>sqlcmd and mongodump are usually installed separately from their servers. Offer a tool
    /// folder automatically only when unambiguous. Never label a folder alone as a running server.</summary>
    public static void AddInstallations(DbFindResult result, IReadOnlyList<DbBinFolder> installations)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(installations);
        foreach (var server in result.Servers.Where(s => s.Running && DbEngines.IsBinary(s.Engine)))
        {
            if (DbTools.DumpTool(server.BinDir, server.Engine) is null)
            {
                var folders = installations.Where(f => f.Engine == server.Engine).Take(2).ToList();
                server.BinDir = folders.Count == 1 ? folders[0].BinDir : string.Empty;
            }

            // The version of the client tool need not match that of the server.
            server.Version = null;
        }

        foreach (var folder in installations)
        {
            if (!DbEngines.IsKnown(folder.Engine) || folder.Engine == DbEngines.Sqlite
                || result.Servers.Any(s => (CustosEdition.IsLegacy || s.Engine == folder.Engine)
                    && s.BinDir.Equals(folder.BinDir, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            result.Servers.Add(new DbCandidate
            {
                Engine = folder.Engine,
                BinDir = folder.BinDir,
                Version = folder.Version,
                Port = DbEngines.DefaultPort(folder.Engine),
            });
        }
    }

    /// <summary>The process identifies a running server even when several clients share a folder such as /usr/bin.
    /// Only a search for offline installations infers the engine from the programs in the folder.</summary>
    public static DbBinFolder? Describe(string binDir, string? runningEngine = null)
    {
        if ((runningEngine ?? DbTools.EngineOf(binDir)) is not { } engine || !DbEngines.IsKnown(engine))
        {
            return null;
        }

        // Older MariaDB installations also use the process name mysqld.
        if (engine == DbEngines.MySql && binDir.Contains("mariadb", StringComparison.OrdinalIgnoreCase))
        {
            engine = DbEngines.MariaDb;
        }

        string? tool = DbTools.DumpTool(binDir, engine);
        return new DbBinFolder(engine, binDir, ProgramVersion(tool) ?? FolderVersion(binDir));
    }

    /// <summary>"8.0" from "MySQL-8.0\bin", "16" from "PostgreSQL\16\bin", "11.4.2" from "mariadb-11.4.2-winx64\bin".</summary>
    public static string? FolderVersion(string binDir)
    {
        ArgumentNullException.ThrowIfNull(binDir);
        string folder = Path.TrimEndingDirectorySeparator(binDir.Replace('\\', Path.DirectorySeparatorChar));
        for (int i = 0; i < 2 && folder.Length > 0; i++)
        {
            folder = Path.GetDirectoryName(folder) ?? string.Empty;
            var match = VersionInName().Match(Path.GetFileName(folder));
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        return null;
    }

    /// <summary>Whether a folder name is that of a panel or a database server.</summary>
    public static bool IsInterestingName(string name) => InterestingName().IsMatch(name)
        || (!CustosEdition.IsLegacy && BinaryInstallers.IsMatch(name));

    private static IEnumerable<string> Interesting(string root, int depth, CancellationToken cancellationToken)
    {
        foreach (string folder in Subfolders(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = Path.GetFileName(folder);
            if (IsInterestingName(name))
            {
                yield return folder;
            }
            else if (depth > 1 && !Skipped.Contains(name))
            {
                foreach (string inner in Interesting(folder, depth - 1, cancellationToken))
                {
                    yield return inner;
                }
            }
        }
    }

    private static void Search(string folder, int depth, List<DbBinFolder> found, HashSet<string> seen, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!seen.Add(folder))
        {
            return;
        }

        if (Describe(folder) is { } described)
        {
            found.Add(described);
            // A tools directory can hold several independent clients. EngineOf returns only the first.
            foreach (string engine in DbEngines.LocalEngines)
            {
                if (engine != described.Engine && DbEngines.IsBinary(engine) && DbTools.DumpTool(folder, engine) is not null)
                {
                    found.Add(new DbBinFolder(engine, folder, null));
                }
            }

            return;
        }

        if (depth == 0)
        {
            return;
        }

        foreach (string inner in Subfolders(folder))
        {
            if (!Skipped.Contains(Path.GetFileName(inner)))
            {
                Search(inner, depth - 1, found, seen, cancellationToken);
            }
        }
    }

    private static string[] Subfolders(string folder)
    {
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
            string[] folders = Directory.GetDirectories(folder, "*", options);
            Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            return folders;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private static string? ProgramVersion(string? program)
    {
        if (program is null || !OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            // The version resource of the .exe: read from the file, the program is not started.
            var info = FileVersionInfo.GetVersionInfo(program);
            return info.FileMajorPart > 0
                ? info.FileBuildPart > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}")
                    : string.Create(CultureInfo.InvariantCulture, $"{info.FileMajorPart}.{info.FileMinorPart}")
                : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static readonly Regex VersionInNameRegex = new(@"(?:^|[^0-9.])(\d{1,2}(?:\.\d{1,3}){0,2})(?:[^0-9.]|$)", RegexOptions.CultureInvariant);

    private static Regex VersionInName() => VersionInNameRegex;

    private static readonly Regex InterestingNameRegex = new(@"^(ospanel|open ?server|openserver|osp|laragon|xampp|wamp|mysql|mariadb|postgres|postgresql|pgsql)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex BinaryInstallers = new(@"^(microsoft sql server|mssql|sqlcmd|firebird|mongo(db|sh)|oracle|instantclient)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static Regex InterestingName() => InterestingNameRegex;
}
