using System.Diagnostics.CodeAnalysis;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Templates;

/// <summary>Checks the recipient's local choices on the service computer. No directory creation,
/// write probes or database connections. The service checks network resources in their own session.</summary>
public static class TemplatePaths
{
    private enum LocalKind { File, Folder, Destination }

    // Pure syntax check shared with binding. Inspect the components before GetFullPath can erase "..".
    internal static bool IsLocal([NotNullWhen(true)] string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal)
            || PathVariables.HasVariables(path) || path.Any(c => char.IsControl(c) || c is '*' or '?')
            || OperatingSystem.IsWindows() && path[0] is '/' or '\\')
        {
            return false;
        }
        string root = Path.GetPathRoot(path)!;
        foreach (string part in path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || OperatingSystem.IsWindows() && !FilePathLimits.IsWindowsCompatibleName(part))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Validate the bound task before preview and again before saving the disabled draft.
    /// Only the selected paths are examined here. The preview walks the contents of source folders.</summary>
    public static void ValidateLocal(TaskDefinition task, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(task);
        token.ThrowIfCancellationRequested();
        var sources = new List<(TaskSource Source, string Path)>();
        var shares = new List<string>();
        var inputs = new List<string>();
        string error = "invalid_source";
        try
        {
            foreach (var source in task.Sources)
            {
                if (source.Kind == SourceKinds.Unc)
                {
                    shares.Add(ShareRoot(source.Path));
                    continue;
                }
                if (source.Kind is not (SourceKinds.File or SourceKinds.Folder))
                {
                    throw new TemplateException(error);
                }
                var kind = source.Kind == SourceKinds.File ? LocalKind.File : LocalKind.Folder;
                string path = Check(source.Path, kind, error, token);
                sources.Add((source, path));
                inputs.Add(path);
            }

            error = "invalid_database";
            FileFilter? filter = null;
            foreach (var server in task.DbServers)
            {
                if (server.Engine == DbEngines.Sqlite)
                {
                    string database = Check(server.DatabasePath, LocalKind.File, error, token);
                    filter ??= new FileFilter(task.Filters);
                    // SQLite can keep the most recent committed pages outside the main file.
                    // The online export owns the whole database, including existing sidecars.
                    foreach (string part in SnapshotScope.SqliteExclusions([database]))
                    {
                        if (part != database)
                        {
                            try { _ = File.GetAttributes(part); }
                            catch (FileNotFoundException) { continue; }
                            Check(part, LocalKind.File, error, token);
                        }
                        if (sources.Exists(s => Selected(s.Source, s.Path, part, filter, token)))
                        {
                            throw new TemplateException(error);
                        }
                        inputs.Add(part);
                    }
                    continue;
                }
                // Firebird's server-side name is not a local file.
                if (!string.IsNullOrEmpty(server.BinDir))
                {
                    Check(server.BinDir, LocalKind.Folder, error, token);
                }
                if (server.Engine is DbEngines.Oracle or DbEngines.SqlServer)
                {
                    string staging = Check(server.BackupDirectory, LocalKind.Folder, error, token);
                    filter ??= new FileFilter(task.Filters);
                    foreach (var (source, root) in sources)
                    {
                        if (source.Kind == SourceKinds.File ? Below(root, staging)
                            : Below(staging, root) && Enters(source, root, staging, filter, token))
                        {
                            throw new TemplateException(error);
                        }
                    }
                    inputs.Add(staging);
                }
            }

            error = "invalid_destination";
            var localTargets = new HashSet<string>(PathNames.Comparer);
            var shareTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in task.Destinations)
            {
                token.ThrowIfCancellationRequested();
                if (target.Kind == DestinationKinds.Unc)
                {
                    string share = ShareRoot(target.Path);
                    if (!shareTargets.Add(share) || shares.Exists(input => input.StartsWith(share, StringComparison.OrdinalIgnoreCase)
                        || share.StartsWith(input, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new TemplateException(error);
                    }
                    continue;
                }
                if (target.Kind != DestinationKinds.Local)
                {
                    continue;
                }
                string folder = Check(target.Path, LocalKind.Destination, error, token);
                // Ordinary jobs can exclude an output folder from the scan. A template must
                // not silently change the scope the recipient chose for a source.
                if (!localTargets.Add(folder) || inputs.Exists(input => Below(folder, input) || Below(input, folder)))
                {
                    throw new TemplateException(error);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            // A filesystem exception can disclose a private path to the calling client or log.
            throw new TemplateException(error);
        }
    }

    // Both separator styles are accepted by the binder. Keep the final separator for
    // component-boundary comparisons, without resolving the server or contacting the share.
    private static string ShareRoot(string path) => path.Replace('\\', '/').TrimEnd('/') + "/";

    private static string Check(string? path, LocalKind kind, string error, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool file = kind == LocalKind.File;
        if (!IsLocal(path) || file && Path.EndsInDirectorySeparator(path))
        {
            throw new TemplateException(error);
        }
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsLinux() && kind != LocalKind.Destination)
        {
            // Pin with O_PATH and no-follow on each component, including the leaf. Do not
            // accidentally open a device, block on a FIFO or touch the live SQLite handle.
            if (file)
            {
                ApplicationFiles.RequireRegularFile(full);
            }
            else
            {
                ApplicationFiles.RequireDirectory(full);
            }
            return full;
        }

        string root = Path.GetPathRoot(full)!;
        if (OperatingSystem.IsWindows() && new DriveInfo(root).DriveType == DriveType.Network)
        {
            throw new TemplateException(error);
        }
        SetManifest.CheckLocalPath(root, full);
        string current = full;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                    || ((attributes & FileAttributes.Directory) != 0) == file)
                {
                    throw new TemplateException(error);
                }
                return full;
            }
            catch (Exception ex) when (kind == LocalKind.Destination && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // A missing destination may be several levels deep. Its first existing
                // ancestor must be a directory, not an ordinary file or a missing drive.
                current = Path.GetDirectoryName(current) ?? throw new TemplateException(error);
            }
        }
    }

    private static bool Below(string path, string folder) =>
        string.Equals(path, folder, PathNames.Comparison)
        || path.StartsWith(folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar,
            PathNames.Comparison);

    // Mirror SourceScanner's selection without a second tree walk. An explicit file bypasses
    // masks. A descendant is included only if the scan would enter each intervening directory.
    private static bool Selected(TaskSource source, string root, string file, FileFilter filter, CancellationToken token)
    {
        if (source.Kind == SourceKinds.File)
        {
            return string.Equals(root, file, PathNames.Comparison);
        }
        return Below(file, root) && Enters(source, root, Path.GetDirectoryName(file), filter, token)
            && filter.IncludesFile(Path.GetFileName(file), Path.GetRelativePath(root, file), file, File.GetAttributes(file));
    }

    private static bool Enters(TaskSource source, string root, string? parent, FileFilter filter, CancellationToken token)
    {
        while (parent is not null && !string.Equals(parent, root, PathNames.Comparison))
        {
            token.ThrowIfCancellationRequested();
            if (!source.Recursive || !filter.IncludesFolder(Path.GetFileName(parent), Path.GetRelativePath(root, parent),
                    parent, File.GetAttributes(parent)))
            {
                return false;
            }
            parent = Path.GetDirectoryName(parent);
        }
        return true;
    }
}
