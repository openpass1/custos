using System.Globalization;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>Database selection and relative paths shared by the backup writer and the local preview.</summary>
public sealed class DbDumpPlan
{
    public IReadOnlyList<(string Name, string File)> Selected { get; }
    public IReadOnlyList<string> Missing { get; }
    public string? UsersFile { get; }

    /// <summary>Reserve a folder before connecting so an unavailable server does not renumber the others.</summary>
    public static string ReserveFolder(string engine, HashSet<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        string folder = engine;
        for (int i = 2; !folders.Add(folder); i++)
        {
            folder = engine + "-" + i.ToString(CultureInfo.InvariantCulture);
        }
        return folder;
    }

    public DbDumpPlan(TaskDefinition task, TaskDatabaseServer server, DbServerInfo info, string folder)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(info);
        var comparer = DbTools.NameComparer(server.Engine, info.CaseSensitiveNames);
        var system = DbTools.SystemDatabases(server.Engine);
        var missing = new List<string>();
        var selected = new List<(string Name, string File)>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DbTools.UsersFileStem };
        if (server.AllDatabases)
        {
            var excluded = server.Exclude.ToHashSet(comparer);
            foreach (string name in info.Databases.Distinct(comparer))
            {
                if (!system.Contains(name, comparer) && !excluded.Contains(name))
                {
                    Add(name);
                }
            }
        }
        else
        {
            var present = info.Databases.ToHashSet(comparer);
            foreach (string name in server.Include.Distinct(comparer))
            {
                // Use the spelling from the inventory. Only binary providers forbid explicitly named system databases.
                if (present.TryGetValue(name, out string? actual) && !(DbEngines.IsBinary(server.Engine) && system.Contains(name, comparer)))
                {
                    Add(actual);
                }
                else
                {
                    missing.Add(name);
                }
            }
        }

        Selected = selected;
        Missing = missing;
        // A workspace grant covers only the named databases, never global roles or password hashes.
        if (DbEngines.IsSqlDump(server.Engine) && server.WorkspaceInstanceId is null && task.WorkspaceDatabaseId is null)
        {
            UsersFile = $"{DbTools.SetFolder}/{folder}/{DbTools.UsersFileStem}.sql";
        }

        void Add(string name)
        {
            string stem = server.Engine == DbEngines.Sqlite && Path.GetExtension(name).ToLowerInvariant() is ".db" or ".sqlite" or ".sqlite3"
                ? Path.GetFileNameWithoutExtension(name) : name;
            selected.Add((name, $"{DbTools.SetFolder}/{folder}/{DbTools.FileName(stem, used)}{DbTools.Extension(server.Engine)}"));
        }
    }
}
