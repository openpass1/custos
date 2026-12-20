using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Linux.Analysis;

/// <summary>Local metadata only. A complete executable toolset does not prove that a connection or export will work.</summary>
internal static class DatabaseToolCheck
{
    internal static DatabaseTools Inspect(string engine, string? configuredDirectory, CancellationToken token) =>
        Inspect(engine, configuredDirectory, LinuxInventory.ReadMountTable(token), token);

    internal static DatabaseTools Inspect(string engine, string? configuredDirectory, MountTable? table, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!DbEngines.IsKnown(engine))
        {
            return new("unknown", string.Empty, null);
        }

        string required = DbTools.NeededTools(engine);
        if (engine == DbEngines.Sqlite)
        {
            return new("embedded", required, null);
        }

        try
        {
            if (table is not null)
            {
                return new Search(engine, required, table, token).Locate(configuredDirectory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unsafe links, inaccessible paths and a truncated search are not evidence of absence.
        }

        return new("unknown", required, null);
    }

    private sealed class Search(string engine, string required, MountTable table, CancellationToken token)
    {
        // Only version and home directories under the fixed PostgreSQL and Oracle roots.
        private int _remaining = 256;

        internal DatabaseTools Locate(string? configuredDirectory)
        {
            if (configuredDirectory is not null)
            {
                // LinuxBackupPlatform falls back only for the three original SQL dump clients
                // and only if the task has no usable directory. Never supplement a partial one.
                if (!string.IsNullOrWhiteSpace(configuredDirectory) && Resolve(configuredDirectory, directory: true) is not null)
                {
                    return InFolder(configuredDirectory);
                }

                if (!DbEngines.IsSqlDump(engine))
                {
                    return new("not_found", required, null);
                }
            }

            string? folder = DbFinder.ToolFolder(engine, path => Resolve(path, directory: false) is not null, Directories);
            if (folder is not null)
            {
                return InFolder(folder);
            }

            if (engine == DbEngines.Oracle)
            {
                // e.g. /usr/lib/oracle/23/client64/bin or /opt/oracle/product/19c/dbhome_1/bin.
                foreach (string root in DbFinder.OracleRoots)
                {
                    foreach (string version in Directories(root, "*"))
                    {
                        foreach (string home in Directories(version, "*").Prepend(version))
                        {
                            var result = InFolder(Path.Combine(home, "bin"));
                            if (result.State != "not_found")
                            {
                                return result;
                            }
                        }
                    }
                }
            }
            else if (engine != DbEngines.SqlServer)
            {
                // No dump binary found. A client shell on its own is still useful to report.
                foreach (string bin in Tool.SystemFolders)
                {
                    if (InFolder(bin) is { State: "incomplete" } partial)
                    {
                        return partial;
                    }
                }
            }

            return new("not_found", required, null);
        }

        private DatabaseTools InFolder(string folder)
        {
            bool any = false;
            bool executable = true;
            bool Present(string path)
            {
                if (Resolve(path, directory: false) is not { } target)
                {
                    return false;
                }

                any = true;
                // X_OK includes the mount's noexec flag and the permissions of this process.
                if (Native.access(target, 1) != 0)
                {
                    if (Marshal.GetLastPInvokeError() != 13) // EACCES
                    {
                        throw new IOException();
                    }

                    executable = false;
                }

                return true;
            }

            bool dump = DbTools.DumpTool(folder, engine, Present) is not null;
            bool query = DbTools.QueryTool(folder, engine, Present) is not null;
            bool globals = engine != DbEngines.PostgreSql || DbTools.DumpAllTool(folder, Present) is not null;
            string state = !any ? "not_found" : !dump || !query || !globals ? "incomplete"
                : !executable ? "not_executable" : "found";
            return new(state, required, folder);
        }

        private string? Resolve(string path, bool directory)
        {
            token.ThrowIfCancellationRequested();
            if (path.Length > 4096 || !Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal)
                || path.Any(char.IsControl) || path.Split('/').Any(part => part is "." or ".."))
            {
                throw new IOException();
            }

            var fact = LinuxInventory.Resolve(path, table, token);
            if (fact.State == "not_found")
            {
                return null;
            }

            if (fact.Resolved is not { } resolved || Native.InspectMode(resolved, out _) is not { } mode)
            {
                throw new IOException();
            }

            return (mode & 0xf000) == (directory ? 0x4000 : 0x8000) ? resolved : null;
        }

        private IEnumerable<string> Directories(string parent, string pattern)
        {
            if (Resolve(parent, directory: true) is not { } root)
            {
                yield break;
            }

            foreach (string path in Directory.EnumerateFileSystemEntries(root))
            {
                token.ThrowIfCancellationRequested();
                if (--_remaining < 0)
                {
                    throw new IOException();
                }

                if (FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(path), ignoreCase: false)
                    && Resolve(path, directory: true) is not null)
                {
                    yield return path;
                }
            }
        }
    }
}
