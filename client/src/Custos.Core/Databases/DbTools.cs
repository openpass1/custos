using System.Text;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>
/// The client programs of a database server (section 6.2) and the names CUSTOS gives to dumps. MySQL and MariaDB use
/// <c>mysqldump</c> and <c>mysql</c> (MariaDB prefers its own <c>mariadb-dump</c> and <c>mariadb</c>), PostgreSQL
/// uses <c>pg_dump</c>, <c>pg_dumpall</c> and <c>psql</c>.
/// </summary>
public static class DbTools
{
    /// <summary>Databases of the server itself; never dumped as a database of their own (section 3.3 of
    /// CUSTOS-remote-pull.md: the same list as custos-helper). Users and rights go to <c>_users.sql</c>.</summary>
    public static IReadOnlyList<string> SystemDatabases(string engine) => engine switch
    {
        DbEngines.PostgreSql => ["template0", "template1"],
        DbEngines.MySql or DbEngines.MariaDb => ["information_schema", "performance_schema", "sys", "mysql"],
        DbEngines.SqlServer => ["master", "tempdb", "model", "msdb"],
        DbEngines.MongoDb => ["admin", "config", "local"],
        _ => [],
    };

    internal static string Extension(string engine) => engine switch
    {
        DbEngines.SqlServer => ".bak",
        DbEngines.Sqlite => ".sqlite",
        DbEngines.Firebird => ".fbk",
        DbEngines.Oracle => ".dmp",
        DbEngines.MongoDb => ".archive",
        _ => ".sql",
    };

    /// <summary>PostgreSQL and MySQL-family servers with lower_case_table_names=0 distinguish case.</summary>
    public static StringComparer NameComparer(string engine, bool caseSensitiveNames = false) =>
        engine == DbEngines.PostgreSql || DbEngines.IsBinary(engine) || caseSensitiveNames ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>pg_dump and psql expand a database name containing '=' or a PostgreSQL URI as libpq connection
    /// settings. Quote such a name as the single dbname value so that it cannot select a different connection.</summary>
    internal static string PostgresDatabaseArgument(string name)
    {
        if (!name.Contains('=', StringComparison.Ordinal) && !name.StartsWith("postgres://", StringComparison.Ordinal)
            && !name.StartsWith("postgresql://", StringComparison.Ordinal))
        {
            return name;
        }

        return "dbname='" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";
    }

    /// <summary>"mysqldump" → "mysqldump.exe" on Windows; unchanged elsewhere (tests on Linux).</summary>
    public static string ExeName(string tool) => OperatingSystem.IsWindows() ? tool + ".exe" : tool;

    /// <summary>The program that dumps one database, or null if the folder has none.</summary>
    public static string? DumpTool(string binDir, string engine) => DumpTool(binDir, engine, File.Exists);

    // Passive analysis supplies a metadata-only lookup that refuses remote mounts, including symlink targets.
    public static string? DumpTool(string binDir, string engine, Func<string, bool> exists) => engine switch
    {
        DbEngines.PostgreSql => Find(binDir, "pg_dump", exists),
        DbEngines.MariaDb => Find(binDir, "mariadb-dump", exists) ?? Find(binDir, "mysqldump", exists),
        DbEngines.MySql => Find(binDir, "mysqldump", exists) ?? Find(binDir, "mariadb-dump", exists),
        DbEngines.Oracle => Find(binDir, "sqlplus", exists),
        DbEngines.SqlServer => Find(binDir, "sqlcmd", exists),
        DbEngines.Firebird => Find(binDir, "gbak", exists),
        DbEngines.MongoDb => Find(binDir, "mongodump", exists),
        _ => null,
    };

    /// <summary>The program that runs queries, or null.</summary>
    public static string? QueryTool(string binDir, string engine) => QueryTool(binDir, engine, File.Exists);

    public static string? QueryTool(string binDir, string engine, Func<string, bool> exists) => engine switch
    {
        DbEngines.PostgreSql => Find(binDir, "psql", exists),
        DbEngines.MariaDb => Find(binDir, "mariadb", exists) ?? Find(binDir, "mysql", exists),
        DbEngines.MySql => Find(binDir, "mysql", exists) ?? Find(binDir, "mariadb", exists),
        DbEngines.Oracle or DbEngines.SqlServer => DumpTool(binDir, engine, exists),
        DbEngines.Firebird => Find(binDir, "isql-fb", exists) ?? Find(binDir, "isql", exists),
        DbEngines.MongoDb => Find(binDir, "mongosh", exists),
        _ => null,
    };

    /// <summary>The program that dumps users and roles of PostgreSQL, or null.</summary>
    public static string? DumpAllTool(string binDir) => DumpAllTool(binDir, File.Exists);

    public static string? DumpAllTool(string binDir, Func<string, bool> exists) => Find(binDir, "pg_dumpall", exists);

    /// <summary>The names of the programs CUSTOS needs, for messages.</summary>
    public static string NeededTools(string engine) => engine switch
    {
        DbEngines.PostgreSql => "pg_dump, pg_dumpall, psql",
        DbEngines.MariaDb => "mariadb-dump (mysqldump), mariadb (mysql)",
        DbEngines.SqlServer => "sqlcmd",
        DbEngines.Oracle => "sqlplus",
        DbEngines.Firebird => "gbak, isql (isql-fb)",
        DbEngines.MongoDb => "mongodump, mongosh",
        DbEngines.Sqlite => string.Empty,
        _ => "mysqldump, mysql",
    };

    /// <summary>The engine a folder of client programs belongs to, or null if it holds none of them.</summary>
    public static string? EngineOf(string binDir)
    {
        if (Find(binDir, "pg_dump") is not null)
        {
            return DbEngines.PostgreSql;
        }

        if (Find(binDir, "mariadb-dump") is not null || Find(binDir, "mariadbd") is not null)
        {
            return DbEngines.MariaDb;
        }

        if (Find(binDir, "mysqldump") is not null)
        {
            // Older MariaDB has only the mysql* names; its folder still says what it is.
            return binDir.Contains("mariadb", StringComparison.OrdinalIgnoreCase) ? DbEngines.MariaDb : DbEngines.MySql;
        }

        return DbEngines.LocalEngines.FirstOrDefault(e => DbEngines.IsBinary(e) && DumpTool(binDir, e) is not null);
    }

    /// <summary>
    /// The name of a dump file: the database name with everything but <c>A-Z a-z 0-9 _ . -</c> replaced by "_" (the
    /// real name is in the manifest), made unique among <paramref name="used"/> with a number ("site_2"). A name that
    /// is empty, starts with a dot or is "_users" (the file of the users) gets a "_" in front.
    /// </summary>
    public static string FileName(string database, HashSet<string> used)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(used);
        var builder = new StringBuilder(database.Length);
        foreach (char c in database)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' ? c : '_');
        }

        string name = builder.ToString();
        if (name.Length == 0 || name[0] == '.' || string.Equals(name, UsersFileStem, StringComparison.OrdinalIgnoreCase))
        {
            name = "_" + name;
        }

        if (name.Length > 120)
        {
            name = name[..120];
        }

        string candidate = name;
        for (int i = 2; !used.Add(candidate); i++)
        {
            candidate = name + "_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return candidate;
    }

    /// <summary>The file of the users and rights of a server: <c>_users.sql</c>.</summary>
    public const string UsersFileStem = "_users";

    /// <summary>The folder of the dumps inside a set.</summary>
    public const string SetFolder = "db";

    private static string? Find(string binDir, string tool, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(binDir))
        {
            return null;
        }

        try
        {
            string path = Path.Combine(binDir, ExeName(tool));
            return (exists ?? File.Exists)(path) ? path : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
