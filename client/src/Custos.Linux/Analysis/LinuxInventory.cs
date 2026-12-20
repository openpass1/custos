using System.ComponentModel;
using Custos.Core.Backup;
using Custos.Service.Platform;

namespace Custos.Linux.Analysis;

/// <summary>A fresh view of the agent's mount namespace. No tasks, traversal, credentials or active probes.</summary>
internal static class LinuxInventory
{
    // A conventional path is a hint, not proof that a particular application uses the directory.
    private static readonly string[] Hints = ["/var/www", "/etc/dovecot", "/etc/postfix", "/var/vmail", "/usr/local/mgr5/etc", "/opt/zextras"];

    internal static AnalysisReport Collect(string[] paths, CancellationToken token, bool overviewIfEmpty = true)
    {
        token.ThrowIfCancellationRequested();
        var storage = paths.Length == 0 && !overviewIfEmpty
            ? new StorageInventory("found", "selected", [], [])
            : ReadStorage(paths, token);
        return new AnalysisReport(DateTimeOffset.UtcNow, storage,
            DatabaseAssessment.Describe(DatabaseDiscovery.Read("/proc", token), token));
    }

    internal static MountTable? ReadMountTable(CancellationToken token)
    {
        try
        {
            using var stream = File.OpenRead("/proc/self/mountinfo");
            var table = ParseMounts(stream, token);
            return Native.MountsChanged(stream.SafeFileHandle) ? null : table;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static MountTable? ParseMounts(FileStream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var entries = new List<MountEntry>();
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (entries.Count >= 8192 || MountTable.Parse(line) is not { MountId: > 0 } entry)
            {
                return null;
            }

            entries.Add(entry);
        }

        var table = new MountTable(entries);
        return table.At("/") is null ? null : table;
    }

    private static StorageInventory ReadStorage(string[] paths, CancellationToken token)
    {
        string scope = paths.Length == 0 ? "overview" : "selected";
        string[] requested = paths.Length == 0 ? Hints : paths;
        StorageInventory Unknown() => new("unknown", scope,
            [.. requested.Select(path => new PathFact(path, "unknown", null, null, []))], []);
        try
        {
            // MountTable.Read is deliberately best effort. A partial table must never assign a
            // missing mount to its parent here. Keep the handle to detect remounts during analysis.
            using var stream = File.OpenRead("/proc/self/mountinfo");
            if (ParseMounts(stream, token) is not { } table)
            {
                return Unknown();
            }

            var facts = requested.Distinct(StringComparer.Ordinal).Select(p => Resolve(p, table, token)).ToArray();
            var mounts = table.Entries.Where(m => table.At(m.MountPoint) == m && ((paths.Length == 0 && m.MountPoint == "/")
                || facts.Any(f => f.MountId == m.MountId)
                || (!MountTable.IsSystem(m.FileSystem) && !DataFolders.IsMountFolder(m.MountPoint)
                    && (paths.Length == 0 || facts.Any(f => f.Resolved is { } path && SnapshotPlan.Inside(m.MountPoint, path))))))
                .OrderBy(m => m.MountPoint, StringComparer.Ordinal).ToArray();
            // Bound even heavily escaped path data well below the 16 MiB IPC frame.
            if (mounts.Length > 256 || mounts.Sum(m => m.MountPoint.Length + m.Root.Length + m.Source.Length)
                + facts.Sum(f => f.Links.Sum(l => l.Length)) > 1_000_000)
            {
                return Unknown();
            }

            List<LogicalVolume> volumes = [];
            string? problem = null;
            if (mounts.Any(IsMapped))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    volumes = Lvm.List(out problem, timeout: TimeSpan.FromSeconds(6));
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    problem = "unknown";
                }
            }

            token.ThrowIfCancellationRequested();
            var result = Describe(mounts, volumes, problem);
            return Native.MountsChanged(stream.SafeFileHandle) ? Unknown() : new("found", scope, facts, result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Unknown();
        }
    }

    private static bool IsMapped(MountEntry mount) => mount.Source.StartsWith("/dev/mapper/", StringComparison.Ordinal)
        || mount.Source.StartsWith("/dev/dm-", StringComparison.Ordinal)
        || File.Exists(FormattableString.Invariant($"/sys/dev/block/{mount.Major}:{mount.Minor}/dm/name"));

    internal static PathFact Resolve(string path, MountTable table, CancellationToken token)
    {
        // Resolve relative link targets before processing '..'. Do not enumerate (or open) the target tree.
        var links = new List<string>();
        var pending = new Queue<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries));
        string current = "/";
        PathFact Failure(string state) => new(path, state, null, null, [.. links]);
        while (pending.TryDequeue(out string? part))
        {
            token.ThrowIfCancellationRequested();
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? "/";
                continue;
            }

            string next = Path.Combine(current, part);
            if (next.Length > 4096 || table.Of(next) is not { } mount)
            {
                return Failure("unknown");
            }

            if (MountTable.IsNetwork(mount.FileSystem) || mount.FileSystem is "autofs" or "proc" or "sysfs"
                || mount.FileSystem.StartsWith("fuse.", StringComparison.Ordinal))
            {
                return new(path, "unsupported", null, mount.MountId, [.. links]);
            }

            if (Native.InspectMode(next, out int error) is not { } mode)
            {
                return Failure(error is 2 or 20 ? "not_found" : "unknown");
            }

            switch (mode & 0xf000)
            {
                case 0xa000: // Symbolic link
                    if (links.Count == 40)
                    {
                        return Failure("link_limit");
                    }

                    string? target;
                    try
                    {
                        target = new FileInfo(next).LinkTarget;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return Failure("unknown");
                    }

                    if (string.IsNullOrEmpty(target) || target.Contains('\uFFFD') || target.Any(char.IsControl))
                    {
                        return Failure("unknown");
                    }

                    links.Add(next);
                    if (target[0] == '/')
                    {
                        current = "/";
                    }

                    pending = new Queue<string>(target.Split('/', StringSplitOptions.RemoveEmptyEntries).Concat(pending));
                    break;
                case 0x8000 when pending.Count != 0 || path.EndsWith('/'):
                    return Failure("not_found");
                case 0x8000 or 0x4000: // Regular file or directory
                    current = next;
                    break;
                default:
                    return Failure("unsupported");
            }
        }

        return table.Of(current) is { } own
            ? new(path, "found", current, own.MountId, [.. links])
            : Failure("unknown");
    }

    internal static VolumeFact[] Describe(MountEntry[] mounts, List<LogicalVolume> volumes, string? problem)
    {
        // Use the backup engine's shared VG budget for the whole selection, including nested mounts and binds.
        var parts = SnapshotPlan.Describe(mounts, volumes, problem);
        return [.. parts.Select(Assess)];
    }

    private static VolumeFact Assess(VolumePart part)
    {
        var m = part.Mount;
        var lv = part.Volume;
        VolumeFact Result(string state, string reason, long? budget = null) =>
            new(m.MountId, m.MountPoint, m.Root, m.FileSystem, FormattableString.Invariant($"{m.Major}:{m.Minor}"),
                SourceMounts.Describe(m).Identity, lv?.FullName ?? (m.FileSystem == "zfs" ? m.Source : null), part.Method, state, reason,
                lv is { IsThin: false } ? lv.GroupFree : null, budget);

        if (MountTable.IsNetwork(m.FileSystem) || MountTable.IsSystem(m.FileSystem))
        {
            return Result("unsupported", "non_local");
        }

        if (m.FileSystem is "btrfs" or "zfs")
        {
            if (m.FileSystem == "zfs" && m.Root != "/")
            {
                return Result("blocked", "zfs_bind");
            }

            // Neither the presence of a tool nor a mounted filesystem proves complete coverage.
            return part.Problem is not null ? Result("blocked", "tool_missing")
                : Result("unknown", m.FileSystem == "btrfs" ? "subvolumes_unverified" : "pool_unverified");
        }

        if (lv is null)
        {
            return IsMapped(m) ? Result("unknown", "lvm_unverified") : Result("unsupported", "plain");
        }

        if (lv.IsSnapshot)
        {
            return Result("unsupported", "snapshot_source");
        }

        if (lv.IsThin)
        {
            return Result("unknown", "thin_pool_unverified");
        }

        if (lv.Attributes.Length < 5 || lv.Attributes[4] != 'a' || lv.Attributes[0] is not ('-' or 'o')
            || lv.Size <= 0 || lv.ExtentSize <= 1 || lv.GroupFree < 0 || m.FileSystem is not ("ext4" or "xfs"))
        {
            return Result("unknown", "lvm_unverified");
        }

        if (!part.CanSnapshot)
        {
            return Result("blocked", "vg_space", 0);
        }

        long budget = part.Extents * lv.ExtentSize;
        if (Tool.Find("lvcreate") is null || Tool.Find("lvremove") is null)
        {
            return Result("blocked", "tool_missing", budget);
        }

        return budget < SnapshotCheck.LowRoomBytes ? Result("review", "low_space", budget)
            : Result("eligible", "lvm_metadata", budget);
    }
}
