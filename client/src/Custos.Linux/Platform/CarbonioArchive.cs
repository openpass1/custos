using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Custos.Service.Platform;

/// <summary>Archives the selected paths from a read-only Carbonio snapshot and publishes a complete archive.</summary>
internal static partial class CarbonioArchive
{
    private const uint RenameNoReplace = 1;
    private const int FileExistsError = 17;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static async Task WriteAsync(string snapshotRoot, IReadOnlyList<string> absolutePaths, string outputPath,
        Func<bool> snapshotValid, CancellationToken token, bool replace = false)
    {
        ArgumentNullException.ThrowIfNull(absolutePaths);
        ArgumentNullException.ThrowIfNull(snapshotValid);
        token.ThrowIfCancellationRequested();
        if (!outputPath.EndsWith(".tar.gz", StringComparison.Ordinal))
        {
            throw new ArgumentException("The Carbonio archive path must end in .tar.gz.", nameof(outputPath));
        }

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshotRoot));
        string[] paths = SnapshotPaths(root, absolutePaths);
        string target = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(target)!;
        using var directoryHandle = Native.open(directory, Native.DirectoryPathFlags & ~(Native.PathOnly | Native.NoFollow));
        if (directoryHandle.IsInvalid)
        {
            var error = new Win32Exception(Marshal.GetLastPInvokeError());
            throw new IOException($"Cannot open the archive directory '{directory}': {error.Message}", error);
        }

        const uint untrustedWrites = (uint)(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
        uint writer = Native.geteuid();
        if (Native.Stat(directoryHandle) is not { } directoryStat || directoryStat.Uid != writer || (directoryStat.Mode & untrustedWrites) != 0)
        {
            throw new IOException($"The archive directory '{directory}' must belong to the user running CUSTOS and must not be writable by group or others.");
        }

        // Keep both names on the directory we opened, even if a path to it is moved during the copy.
        string descriptor = directoryHandle.DangerousGetHandle().ToInt64().ToString(CultureInfo.InvariantCulture);
        string directoryAlias = "/proc/self/fd/" + descriptor;
        string targetName = Path.GetFileName(target);
        string targetAlias = Path.Combine(directoryAlias, targetName);
        if (!replace && Path.Exists(targetAlias))
        {
            throw AlreadyExists(target);
        }

        string temporaryName = $".custos-carbonio-{Guid.NewGuid():N}.partial";
        string temporary = Path.Combine(directoryAlias, temporaryName);
        bool created = false;
        try
        {
            var file = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                UnixCreateMode = PrivateFile,
            });
            created = true;
            await using (file.ConfigureAwait(false))
            {
                if (Native.Stat(file.SafeFileHandle) is not { } fileStat || fileStat.Uid != writer
                    || File.GetUnixFileMode(file.SafeFileHandle) != PrivateFile)
                {
                    throw new IOException($"The filesystem at '{directory}' did not create an archive file owned by the user running CUSTOS with mode 0600.");
                }

                await CopyArchiveAsync(root, paths, file, token).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            if (!snapshotValid())
            {
                throw new IOException("The Carbonio snapshot is no longer valid. The archive was not published.");
            }

            token.ThrowIfCancellationRequested();
            if (replace)
            {
                File.Move(temporary, targetAlias, overwrite: true);
            }
            else if (RenameAt(directoryHandle, temporaryName, directoryHandle, targetName, RenameNoReplace) != 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == FileExistsError)
                {
                    throw AlreadyExists(target);
                }

                var failure = new Win32Exception(error);
                throw new IOException($"Cannot publish the Carbonio archive '{target}': {failure.Message}", failure);
            }

            created = false;
            if (SyncDirectory(directoryHandle) != 0)
            {
                var error = new Win32Exception(Marshal.GetLastPInvokeError());
                throw new IOException($"The archive '{target}' was published but its directory could not be flushed to disk: {error.Message}", error);
            }
        }
        catch (Exception failure)
        {
            if (created)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"Cannot remove partial archive '{Path.Combine(directory, temporaryName)}'.",
                        new AggregateException(failure, cleanup));
                }
            }

            throw;
        }
    }

    private static string[] SnapshotPaths(string root, IReadOnlyList<string> absolutePaths)
    {
        if (!Directory.Exists(root) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"The Carbonio snapshot root '{root}' must be an accessible directory.");
        }

        if (absolutePaths.Count == 0)
        {
            throw new ArgumentException("Select at least one path to archive from the Carbonio snapshot.", nameof(absolutePaths));
        }

        var relativePaths = new string[absolutePaths.Count];
        for (int i = 0; i < absolutePaths.Count; i++)
        {
            string path = absolutePaths[i];
            if (!Path.IsPathFullyQualified(path) || path.EndsWith('/') || Path.GetFullPath(path) != path)
            {
                throw new ArgumentException($"The selected path '{path}' must be an absolute, canonical path below the filesystem root.",
                    nameof(absolutePaths));
            }

            string relative = path[1..];
            string[] parts = relative.Split('/');
            string item = root;
            for (int part = 0; part < parts.Length; part++)
            {
                item = Path.Combine(item, parts[part]);
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(item);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    throw new IOException($"The selected path '{path}' is missing from the Carbonio snapshot.", ex);
                }

                if (part < parts.Length - 1
                    && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                {
                    throw new IOException($"The parent '{item}' of selected path '{path}' must be a directory without a symbolic link.");
                }
            }

            relativePaths[i] = relative;
        }

        return relativePaths;
    }

    private static async Task CopyArchiveAsync(string root, string[] paths, Stream output, CancellationToken token)
    {
        string tar = Tool.Find("tar") ?? throw new IOException("GNU tar is not installed.");
        var start = new ProcessStartInfo(tar)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        string[] options = ["--create", "--gzip", "--file=-", "--numeric-owner", "--acls", "--xattrs", "--xattrs-include=*",
            "--selinux", "--sparse", "--one-file-system", "-C", root, "--"];
        foreach (string argument in options.Concat(paths))
        {
            start.ArgumentList.Add(argument);
        }

        // Prevent environment options or an alternate gzip in PATH from changing what a privileged tar does.
        start.Environment.Remove("TAR_OPTIONS");
        start.Environment.Remove("GZIP");
        start.Environment["PATH"] = "/usr/bin:/bin";
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start GNU tar.");
        process.StandardInput.Close();
        Task<string> errors = ReadErrorsAsync(process.StandardError);
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(output, token).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // It exited while we were stopping it.
                }
            }

            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            throw;
        }

        string details = await errors.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            string reason = Tool.Reason(details, "tar", process.ExitCode);
            throw new IOException($"GNU tar could not archive the Carbonio snapshot: {reason}");
        }
    }

    private static async Task<string> ReadErrorsAsync(StreamReader reader)
    {
        const int maxDetails = 4096;
        var details = new StringBuilder();
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) != 0)
        {
            details.Append(buffer, 0, Math.Min(read, maxDetails - details.Length));
        }

        return details.ToString();
    }

    private static IOException AlreadyExists(string path) => new($"The Carbonio archive '{path}' already exists.");

    // On Unix File.Move without overwrite can still race another writer's rename after checking the name.
    [LibraryImport("libc", EntryPoint = "renameat2", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameAt(SafeFileHandle sourceDirectory, string source, SafeFileHandle targetDirectory, string target, uint flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int SyncDirectory(SafeFileHandle directory);
}
