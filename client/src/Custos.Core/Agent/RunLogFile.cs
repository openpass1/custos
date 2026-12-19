using System.Globalization;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Ipc;

namespace Custos.Core.Agent;

/// <summary>
/// The log file of one run (section 6.10): <c>logs\runs\2026-11\2026-11-04 16-41-03 Docs 1a2b3c4d.log</c>, a folder for
/// each month, UTF-8, one line per message with the local time (<see cref="LogText"/>). A file that cannot be written
/// does not stop the run.
/// </summary>
public sealed class RunLogFile : IRunLog, IDisposable
{
    private const string MonthFormat = "yyyy-MM";
    private static readonly EnumerationOptions LocalEntries = new() { AttributesToSkip = FileAttributes.ReparsePoint };

    private readonly StreamWriter? _writer;
    private readonly Lock _lock = new();

    private RunLogFile(string path, StreamWriter? writer)
    {
        Path = path;
        _writer = writer;
    }

    public string Path { get; }
    public string? WrittenPath => _writer is null ? null : Path;

    public static RunLogFile Create(string folder, string taskName, string runId, DateTimeOffset startedAt)
    {
        ArgumentNullException.ThrowIfNull(runId);
        var local = startedAt.ToLocalTime();
        string name = string.Create(CultureInfo.InvariantCulture,
            $"{local:yyyy-MM-dd HH-mm-ss} {SetNaming.CleanName(taskName)} {runId[..Math.Min(8, runId.Length)]}.log");
        string month = System.IO.Path.Combine(folder, local.ToString(MonthFormat, CultureInfo.InvariantCulture));
        string path = System.IO.Path.Combine(month, name);
        try
        {
            if (new DirectoryInfo(folder).LinkTarget is not null || new DirectoryInfo(month).LinkTarget is not null)
            {
                return new RunLogFile(path, null);
            }
            Directory.CreateDirectory(month);
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            return new RunLogFile(path, new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { AutoFlush = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RunLogFile(path, null);
        }
    }

    void IRunLog.Write(RunLogLevel level, string message) => Write(level, message);

    public void Write(RunLogLevel level, string text)
    {
        if (_writer is null)
        {
            return;
        }

        string line = LogText.Format(DateTimeOffset.Now, LogLineLevels.From(level), null, text);
        lock (_lock)
        {
            try
            {
                _writer.WriteLine(line);
            }
            catch (IOException)
            {
                // The disk with the logs is full or gone; the run goes on.
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try
            {
                _writer?.Dispose();
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    /// The log file of a run (its name ends with the first 8 characters of the run id), or null when it is gone. Looks
    /// in the folders of the months and in the folder itself, where versions before 0.5 put every file.
    /// </summary>
    public static string? Find(string folder, string runId)
    {
        ArgumentNullException.ThrowIfNull(runId);
        if (!Guid.TryParseExact(runId, "D", out _))
        {
            return null;
        }

        try
        {
            // Older filenames identify a run by a prefix. Never return another run's log on a collision.
            string pattern = "* " + runId[..8].ToLowerInvariant() + ".log";
            var matches = RunFolders(folder).SelectMany(dir => dir.EnumerateFiles(pattern, LocalEntries))
                .Where(file => IsRunName(file.Name)).Take(2).ToList();
            return matches.Count == 1 ? matches[0].FullName : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // Only the two owned log areas, including the flat layout used before 0.5. A link inside
    // either tree must never enlarge the scope of a log request or the scheduled cleanup.
    private static IEnumerable<DirectoryInfo> RunFolders(string folder)
    {
        var root = new DirectoryInfo(folder);
        if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            yield break;
        }

        foreach (var area in new[] { root, new DirectoryInfo(System.IO.Path.Combine(folder, "applications")) })
        {
            if (!area.Exists || (area.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            yield return area;
            foreach (var month in area.EnumerateDirectories("*", LocalEntries))
            {
                if (IsMonth(month.Name))
                {
                    yield return month;
                }
            }
        }
    }

    private static bool IsRunName(string name) =>
        name.Length >= 33 && name[10] == ' ' && name[^13] == ' '
        && uint.TryParse(name.AsSpan(name.Length - 12, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _)
        && DateTime.TryParseExact(name.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>Deletes run logs older than the retention period, and the folders of months left empty.</summary>
    public static int DeleteOld(string folder, DateTimeOffset before)
    {
        int deleted = 0;
        try
        {
            foreach (var directory in RunFolders(folder))
            {
                foreach (var file in directory.EnumerateFiles("*.log", LocalEntries))
                {
                    try
                    {
                        if (IsRunName(file.Name) && file.LastWriteTimeUtc < before.UtcDateTime)
                        {
                            file.Delete();
                            deleted++;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                if (IsMonth(directory.Name) && !directory.EnumerateFileSystemInfos().Any())
                {
                    directory.Delete();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A concurrent run or an inaccessible folder can wait for the next cleanup.
        }

        return deleted;
    }

    /// <summary>
    /// Puts the files that versions before 0.5 kept all in one folder into the folders of their months, by the date at the
    /// start of the name. A file that cannot be moved stays where it is.
    /// </summary>
    /// <returns>How many files were moved.</returns>
    public static int MoveToMonthFolders(string folder)
    {
        var root = new DirectoryInfo(folder);
        if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return 0;
        }

        int moved = 0;
        foreach (var file in root.EnumerateFiles("*.log", LocalEntries).ToList())
        {
            if (file.Name.Length < 11 || file.Name[10] != ' '
                || !DateTime.TryParseExact(file.Name.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                continue;
            }

            try
            {
                string month = System.IO.Path.Combine(folder, day.ToString(MonthFormat, CultureInfo.InvariantCulture));
                string target = System.IO.Path.Combine(month, file.Name);
                if (new DirectoryInfo(month).LinkTarget is not null || File.Exists(target))
                {
                    continue;
                }

                Directory.CreateDirectory(month);
                file.MoveTo(target);
                moved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return moved;
    }

    private static bool IsMonth(string name) =>
        DateTime.TryParseExact(name, MonthFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
