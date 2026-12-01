using System.Globalization;
using Custos.Core.Backup;

namespace Custos.Service.Platform;

/// <summary>Memory and CPU resources that the Linux kernel makes available to the backup process.</summary>
internal static class LinuxBackupResources
{
    private static readonly Lazy<int?> Cores = new(() => ReadPhysicalCores(
        "/proc/self/status", "/sys/devices/system/cpu", Environment.ProcessorCount));

    public static int? PhysicalCores => Cores.Value;

    public static CompressionMemory? ReadCompressionMemory(string meminfo = "/proc/meminfo",
        string cgroup = "/proc/self/cgroup", string mountinfo = "/proc/self/mountinfo")
    {
        string[] entries = ReadLines(meminfo);
        long? available = ReadMemoryKb(entries, "MemAvailable:") ?? ReadMemoryKb(entries, "MemFree:");
        return available is { } bytes ? new CompressionMemory(bytes, AvailableLimitBytes: ReadCgroupMemory(cgroup, mountinfo)) : null;
    }

    private static long? ReadMemoryKb(string[] entries, string key)
    {
        string? value = entries.FirstOrDefault(line => line.StartsWith(key, StringComparison.Ordinal));
        string[] fields = value?[key.Length..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        return fields is [var count, "kB"] && ParseBytes(count) is { } kb && kb <= long.MaxValue / 1024 ? kb * 1024 : null;
    }

    internal static long? ReadCgroupMemory(string cgroup, string mountinfo)
    {
        string? unified = null;
        string? legacy = null;
        foreach (string line in ReadLines(cgroup))
        {
            if (line.Split(':', 3) is [var id, var controllers, var path])
            {
                if (id == "0" && controllers.Length == 0)
                {
                    unified = path;
                }
                else if (HasMemoryController(controllers))
                {
                    legacy = path;
                }
            }
        }

        long? available = null;
        foreach (string line in ReadLines(mountinfo))
        {
            var mount = MountTable.Parse(line);
            bool v2 = mount?.FileSystem == "cgroup2";
            string? path = mount?.FileSystem switch
            {
                "cgroup2" => unified,
                "cgroup" when HasMemoryController(line[(line.LastIndexOf(' ') + 1)..]) => legacy,
                _ => null,
            };
            if (mount is null || path is null || CgroupDirectory(mount, path) is not { } directory)
            {
                continue;
            }

            string limitFile = v2 ? "memory.max" : "memory.limit_in_bytes";
            string currentFile = v2 ? "memory.current" : "memory.usage_in_bytes";
            string root = Path.TrimEndingDirectorySeparator(mount.MountPoint);
            for (string? group = directory; group is not null; group = Path.GetDirectoryName(group))
            {
                // A v1 ancestor with hierarchical accounting turned off does not constrain its descendants.
                bool applies = v2 || group == directory || ReadValue(Path.Combine(group, "memory.use_hierarchy")) != "0";
                if (applies && ParseBytes(ReadValue(Path.Combine(group, limitFile))) is { } limit
                    && ParseBytes(ReadValue(Path.Combine(group, currentFile))) is { } current)
                {
                    long remaining = Math.Max(0, limit - current);
                    available = Math.Min(available ?? remaining, remaining);
                }

                if (group == root)
                {
                    break;
                }
            }
        }

        return available;
    }

    private static bool HasMemoryController(string controllers) => controllers.Split(',').Contains("memory", StringComparer.Ordinal);

    private static string? CgroupDirectory(MountEntry mount, string membership)
    {
        string root = mount.Root.TrimEnd('/');
        string path = membership.TrimEnd('/');
        string relative;
        if (path == root || membership == "/")
        {
            // Inside a cgroup namespace the process can see its own system cgroup as /.
            relative = string.Empty;
        }
        else if (path.StartsWith(root + "/", StringComparison.Ordinal))
        {
            relative = path[(root.Length + 1)..];
        }
        else
        {
            return null;
        }

        if (Path.IsPathRooted(relative) || relative.Split('/').Any(part => part is "." or ".."))
        {
            return null;
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(mount.MountPoint, relative)));
    }

    internal static int? ReadPhysicalCores(string status, string cpuRoot, int processorCount)
    {
        const string key = "Cpus_allowed_list:";
        string? allowed = ReadLines(status).FirstOrDefault(line => line.StartsWith(key, StringComparison.Ordinal));
        if (allowed is null)
        {
            return null;
        }

        var ranges = new List<(int First, int Last)>();
        foreach (string range in allowed[key.Length..].Trim().Split(','))
        {
            var bounds = range.Split('-', 2);
            if (!int.TryParse(bounds[0], NumberStyles.None, CultureInfo.InvariantCulture, out int first)
                || !int.TryParse(bounds[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int last) || last < first)
            {
                return null;
            }

            ranges.Add((first, last));
        }

        try
        {
            var cores = new HashSet<string>(StringComparer.Ordinal);
            long expectedCpus = ranges.Sum(range => (long)range.Last - range.First + 1);
            int seen = 0;
            foreach (string cpu in Directory.EnumerateDirectories(cpuRoot, "cpu*"))
            {
                if (!int.TryParse(Path.GetFileName(cpu).AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                    || !ranges.Any(range => number >= range.First && number <= range.Last))
                {
                    continue;
                }

                string topology = Path.Combine(cpu, "topology");
                string? siblings = ReadValue(Path.Combine(topology, "core_cpus_list"))
                    ?? ReadValue(Path.Combine(topology, "thread_siblings_list"));
                if (string.IsNullOrEmpty(siblings))
                {
                    return null;
                }

                cores.Add(siblings);
                seen++;
            }

            return seen == expectedCpus && cores.Count > 0 ? Math.Min(cores.Count, processorCount) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string[] ReadLines(string path)
    {
        try
        {
            return File.ReadAllLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? ReadValue(string path) => ReadLines(path).FirstOrDefault()?.Trim();

    private static long? ParseBytes(string? value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes)
        ? bytes : null;
}
