using Custos.Core.Model;

namespace Custos.Core.Backup;

/// <summary>A file found in a source.</summary>
public sealed class ScannedFile
{
    public required int SourceIndex { get; init; }

    /// <summary>Path below the source folder; for a file source, the file name.</summary>
    public required string RelativePath { get; init; }

    /// <summary>Full path as the user knows it, for example <c>D:\Data\a.txt</c>. Key of the change tracking.</summary>
    public required string OriginalPath { get; init; }

    /// <summary>Path to open: inside the shadow copy when there is one.</summary>
    public required string ReadPath { get; init; }

    public required long Size { get; init; }

    public required DateTime LastWriteUtc { get; init; }

    public required DateTime CreationUtc { get; init; }

    public required FileAttributes Attributes { get; init; }

    // Only populated for files that are candidates for reuse. The actual copy may read newer bytes.
    internal string? ComparedSha256 { get; set; }

    public FileStamp Stamp => new(Size, LastWriteUtc.Ticks, ComparedSha256);
}

/// <summary>Change tracking for a committed file. Older databases have no digest and cannot prove equality.</summary>
public readonly record struct FileStamp(long Size, long ModifiedTicks, string? Sha256 = null);

/// <summary>What one source contained.</summary>
public sealed class SourceScan
{
    /// <summary>False when the source folder or file does not exist.</summary>
    public required bool Found { get; init; }

    public required bool IsFile { get; init; }

    public required List<ScannedFile> Files { get; init; }

    /// <summary>Every folder below the source folder that was scanned, relative to it.</summary>
    public required List<string> Folders { get; init; }

    /// <summary>Folders that could not be read.</summary>
    public required int UnreadableFolders { get; init; }
}

/// <summary>Walks a source folder, applying the task filters. Symbolic links and junctions to folders are not
/// followed, so a source never leads outside itself or into a loop.</summary>
public static class SourceScanner
{
    private static readonly EnumerationOptions OneLevel = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
    };

    /// <param name="source">The source as configured.</param>
    /// <param name="index">Its position in the task.</param>
    /// <param name="readRoot">Where to read it: the source path itself or its location inside a shadow copy.</param>
    /// <param name="onProblem">Called for a folder or file that cannot be read: path and reason.</param>
    /// <param name="skipFolder">Why a folder below the source is not read at all (<see cref="IBackupPlatform.SkipFolder"/>), or null.</param>
    /// <param name="onSkipped">Called for such a folder: path and reason.</param>
    /// <param name="isRegularFile">Platform check that a file can be read as ordinary data.</param>
    /// <param name="excludeFolder">Whether an original folder and its corresponding read path are excluded.</param>
    /// <param name="onOmitted">In strict mode report links and special files that would otherwise be skipped or followed.</param>
    public static SourceScan Scan(
        TaskSource source,
        int index,
        string readRoot,
        FileFilter filter,
        Action<string, string> onProblem,
        CancellationToken cancellationToken,
        Func<string, string?>? skipFolder = null,
        Action<string, string>? onSkipped = null,
        Func<string, bool>? isRegularFile = null,
        Func<string, string, bool>? excludeFolder = null,
        Action<string, bool>? onOmitted = null)
    {
        var files = new List<ScannedFile>();
        var folders = new List<string>();
        var (found, isFile, unreadable) = Walk(source, readRoot, filter,
            (info, relative, original) => files.Add(Describe(index, relative, original, info)),
            folders.Add, onProblem, skipFolder, onSkipped, isRegularFile, excludeFolder, onOmitted, cancellationToken);
        files.Sort((a, b) => PathNames.Comparer.Compare(a.RelativePath, b.RelativePath));
        folders.Sort(PathNames.Comparer);
        return new SourceScan { Found = found, IsFile = isFile, Files = files, Folders = folders, UnreadableFolders = unreadable };
    }

    /// <summary>Reads source sizes using the backup's filters without keeping a file list or opening file contents.</summary>
    public static bool Measure(TaskSource source, string readRoot, FileFilter filter, Action<long> addBytes,
        Action<string, string> onProblem, CancellationToken cancellationToken,
        Func<string, string?>? skipFolder = null, Func<string, bool>? isRegularFile = null,
        Func<string, string, bool>? excludeFolder = null, Action<string, string>? onFile = null,
        Action<string>? onFolder = null, Action<string, string>? onExcluded = null)
    {
        ArgumentNullException.ThrowIfNull(addBytes);
        return Walk(source, readRoot, filter, (info, relative, original) =>
        {
            addBytes(FileContentInfo(info).Length);
            onFile?.Invoke(relative, original);
        }, onFolder, onProblem,
            skipFolder, null, isRegularFile, excludeFolder, null, cancellationToken, onExcluded).Found;
    }

    private static (bool Found, bool IsFile, int Unreadable) Walk(TaskSource source, string readRoot, FileFilter filter,
        Action<FileInfo, string, string> addFile, Action<string>? addFolder, Action<string, string> onProblem,
        Func<string, string?>? skipFolder, Action<string, string>? onSkipped,
        Func<string, bool>? isRegularFile, Func<string, string, bool>? excludeFolder, Action<string, bool>? onOmitted, CancellationToken cancellationToken,
        Action<string, string>? onExcluded = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(readRoot);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(onProblem);
        cancellationToken.ThrowIfCancellationRequested();
        string originalRoot = TrimSeparator(source.Path);

        if (File.Exists(readRoot))
        {
            if (isRegularFile?.Invoke(readRoot) == false)
            {
                throw new BackupException(Messages.SourceNotRegular);
            }

            var info = new FileInfo(readRoot);
            addFile(info, info.Name, originalRoot);
            return (true, true, 0);
        }

        if (!Directory.Exists(readRoot))
        {
            return (false, false, 0);
        }

        int unreadable = 0;
        var pending = new Stack<(string ReadPath, string Relative)>();
        pending.Push((readRoot, string.Empty));
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (readDir, relativeDir) = pending.Pop();
            HashSet<string>? replacementNames = null;
            foreach (var listed in Entries(readDir, ex =>
            {
                unreadable++;
                onProblem(Combine(originalRoot, relativeDir), ex.Message);
            }, cancellationToken))
            {
                var entry = listed;
                string relative = relativeDir.Length == 0 ? entry.Name : Path.Combine(relativeDir, entry.Name);
                string original = Combine(originalRoot, relative);
                FileAttributes attributes;
                try
                {
                    if (!OperatingSystem.IsWindows() && entry.Name.Contains('�', StringComparison.Ordinal))
                    {
                        // POSIX directory entries have byte names. .NET substitutes U+FFFD for malformed UTF-8.
                        // Reopen the spelling CUSTOS can actually store, once. This also handles a real U+FFFD
                        // file and an invalid sibling that both appear under the same .NET name.
                        bool potentiallyIncluded = entry is DirectoryInfo
                            ? source.Recursive && filter.IncludesFolder(entry.Name, relative, original, 0)
                            : filter.IncludesFile(entry.Name, relative, original, 0);
                        if (!potentiallyIncluded)
                        {
                            onExcluded?.Invoke(original, Messages.SelectionFiltered);
                            continue;
                        }

                        if (!(replacementNames ??= new(StringComparer.Ordinal)).Add(entry.Name))
                        {
                            unreadable++;
                            onProblem(original, Messages.SourceNameAmbiguous);
                            continue;
                        }

                        try
                        {
                            attributes = File.GetAttributes(entry.FullName);
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                        {
                            unreadable++;
                            onProblem(original, Messages.SourceNameAmbiguous);
                            continue;
                        }

                        entry = attributes.HasFlag(FileAttributes.Directory)
                            ? new DirectoryInfo(entry.FullName) : new FileInfo(entry.FullName);
                    }
                    else
                    {
                        attributes = entry.Attributes;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    onProblem(original, ex.Message);
                    continue;
                }

                if (onOmitted is not null && (attributes & FileAttributes.ReparsePoint) != 0)
                {
                    onOmitted(original, true);
                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    var reason = source.Recursive ? filter.FolderExclusion(entry.Name, relative, original, attributes) : null;
                    if (!source.Recursive || reason is not null || IsLink(entry, attributes))
                    {
                        onExcluded?.Invoke(original, !source.Recursive ? Messages.SelectionNonRecursive : reason?.Reason ?? Messages.SelectionDirectoryLink);
                        onOmitted?.Invoke(original, false);
                        continue;
                    }

                    if (excludeFolder?.Invoke(entry.FullName, original) == true)
                    {
                        onExcluded?.Invoke(original, Messages.SelectionDestination);
                        continue;
                    }

                    if (skipFolder?.Invoke(entry.FullName) is { } skipped)
                    {
                        onExcluded?.Invoke(original, skipped);
                        onSkipped?.Invoke(original, skipped);
                        continue;
                    }

                    addFolder?.Invoke(relative);
                    pending.Push((entry.FullName, relative));
                }
                else if (filter.FileExclusion(entry.Name, relative, original, attributes) is not { } exclusion)
                {
                    try
                    {
                        if (isRegularFile?.Invoke(entry.FullName) != false)
                        {
                            addFile((FileInfo)entry, relative, original);
                        }
                        else
                        {
                            onExcluded?.Invoke(original, Messages.SourceNotRegular);
                            onOmitted?.Invoke(original, false);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        onProblem(original, ex.Message);
                    }
                }
                else
                {
                    onExcluded?.Invoke(original, exclusion.Reason);
                    onOmitted?.Invoke(original, false);
                }
            }
        }

        return (true, false, unreadable);
    }

    private static IEnumerable<FileSystemInfo> Entries(string path, Action<Exception> onProblem, CancellationToken cancellationToken)
    {
        IEnumerator<FileSystemInfo>? entries = null;
        try
        {
            entries = new DirectoryInfo(path).EnumerateFileSystemInfos("*", OneLevel).GetEnumerator();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            onProblem(ex);
        }

        if (entries is null)
        {
            yield break;
        }

        using (entries)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileSystemInfo? entry = null;
                try
                {
                    if (entries.MoveNext())
                    {
                        entry = entries.Current;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    onProblem(ex);
                }

                if (entry is null)
                {
                    yield break;
                }

                yield return entry;
            }
        }
    }

    /// <summary>Name the source gets inside a set when the top folder is kept: <c>D:\Data</c> → <c>Data</c>,
    /// <c>D:\</c> → <c>D</c>, <c>\\nas\share</c> → <c>share</c>.</summary>
    public static string TopFolderName(string sourcePath)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        bool drivePath = sourcePath.Length >= 3 && char.IsAsciiLetter(sourcePath[0])
            && sourcePath[1] == ':' && sourcePath[2] is '\\' or '/';
        if (!OperatingSystem.IsWindows() && (drivePath || BackupEngine.IsNetworkPath(sourcePath)))
        {
            // Only a drive path or UNC uses Windows separators when read on Unix.
            sourcePath = sourcePath.Replace('\\', '/');
        }

        string trimmed = TrimSeparator(sourcePath);
        if (drivePath && trimmed.Length == 2)
        {
            return trimmed[..1];
        }

        string name = Path.GetFileName(trimmed);
        if (name.Length == 0)
        {
            // A root. Windows counts the share as part of a network root, so the last part is taken by hand:
            // "D:\" → "D", "\\nas\share" → "share".
            string[] parts = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            name = parts.Length == 0 ? string.Empty : parts[^1].Replace(":", string.Empty, StringComparison.Ordinal);
        }

        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        return name.Length == 0 ? "Source" : name;
    }

    public static string UniqueTargetName(HashSet<string> used, string name)
    {
        ArgumentNullException.ThrowIfNull(used);
        string candidate = name;
        for (int i = 2; !used.Add(candidate); i++)
        {
            string extension = Path.GetExtension(name);
            candidate = string.Concat(Path.GetFileNameWithoutExtension(name), " (", i.ToString(System.Globalization.CultureInfo.InvariantCulture), ")", extension);
        }

        return candidate;
    }

    // On Unix FileInfo describes the link itself, but an ordinary file read follows it.
    // Keep the approved path and name. Directory links and disallowed application links
    // are filtered by Walk before this point.
    private static FileInfo FileContentInfo(FileInfo info) =>
        !OperatingSystem.IsWindows() && (info.Attributes & FileAttributes.ReparsePoint) != 0
            && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target ? target : info;

    private static ScannedFile Describe(int index, string relative, string original, FileInfo info)
    {
        var content = FileContentInfo(info);
        return new ScannedFile
        {
            SourceIndex = index,
            RelativePath = relative,
            OriginalPath = original,
            ReadPath = info.FullName,
            Size = content.Length,
            LastWriteUtc = content.LastWriteTimeUtc,
            CreationUtc = content.CreationTimeUtc,
            Attributes = info.Attributes,
        };
    }

    // A junction or symbolic link. Other reparse points (deduplicated or cloud files) are ordinary folders here.
    private static bool IsLink(FileSystemInfo entry, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0)
        {
            return false;
        }

        try
        {
            return entry.LinkTarget is not null;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static string Combine(string root, string relative) => relative.Length == 0 ? root : Path.Combine(root, relative);

    private static string TrimSeparator(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            // A backslash is an ordinary Unix filename byte, including at the end of a directory name.
            string native = path.TrimEnd('/');
            return native.Length == 0 ? path : native;
        }

        string trimmed = path.TrimEnd('\\', '/');
        // Keep the separator of a drive root: "D:" alone means "current folder on D:".
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + Path.DirectorySeparatorChar : trimmed.Length == 0 ? path : trimmed;
    }
}
