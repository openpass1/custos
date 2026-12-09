using Custos.Core.Backup;

namespace Custos.Service.Platform;

/// <summary>All archive paths are relative to the root filesystem whose snapshot supplies the entire backup.</summary>
internal sealed record CarbonioBackupPlan(VolumePart Source, IReadOnlyList<string> ArchivePaths, IReadOnlyList<string> MailRoots)
{
    internal static CarbonioBackupPlan Discover(TextWriter report, bool checkSpace)
    {
        var sources = ReadSources(out var mailRoots);
        foreach (string path in sources)
        {
            report.WriteLine("  " + path);
        }

        var logicalVolumes = Lvm.List(out string? problem);
        return new CarbonioBackupPlan(SelectVolume(sources, MountTable.Read(), logicalVolumes, problem, checkSpace), sources, mailRoots);
    }

    // Repeat discovery immediately after snapshot creation so a new or relocated volume cannot quietly fall out of the archive.
    internal void ConfirmLayout(string snapshot, CancellationToken token)
    {
        var paths = ReadSources(out var mailRoots);
        if (!ArchivePaths.SequenceEqual(paths, StringComparer.Ordinal) || !MailRoots.SequenceEqual(mailRoots, StringComparer.Ordinal)
            || RootMount(paths, MountTable.Read()) != Source.Mount)
        {
            throw new IOException(LinuxStrings.CliCarbonioLayoutChanged);
        }

        CarbonioMailLinks.Validate(snapshot, MailRoots, ArchivePaths, token);
    }

    private static IReadOnlyList<string> ReadSources(out IReadOnlyList<string> mailRoots)
    {
        CarbonioInventory.CheckLocalServer();
        var volumes = CarbonioInventory.ReadVolumes();
        if (!volumes.Any(v => v.Current && v.Type == "primaryMessage") || volumes.Any(v => !Directory.Exists(v.Path)))
        {
            throw new IOException(LinuxStrings.CliCarbonioVolumeError);
        }

        mailRoots = [.. volumes.Select(v => Native.ResolvePath(v.Path)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        List<string> paths = ["/opt/zextras", .. volumes.Select(v => v.Path), .. CarbonioDatabasePaths.Discover()];
        foreach (string config in new[] { "/etc/zextras", "/etc/carbonio", "/var/lib/service-discover" })
        {
            if (Path.Exists(config))
            {
                paths.Add(config);
            }
        }

        return ArchiveRoots(paths);
    }

    private static MountEntry RootMount(IReadOnlyList<string> paths, MountTable mounts)
    {
        var root = mounts.At("/");
        if (root is not { Root: "/", FileSystem: "ext4" or "xfs" })
        {
            throw new IOException(LinuxStrings.CliCarbonioRootFs);
        }

        foreach (string path in paths)
        {
            // A bind mount can point elsewhere on the same device. Its live path then differs from the path on the snapshot.
            if (mounts.Of(path) != root || mounts.Below(path).Any())
            {
                throw new IOException(LinuxStrings.Format(LinuxStrings.CliCarbonioOtherMount, path));
            }
        }

        return root;
    }

    internal static VolumePart SelectVolume(IReadOnlyList<string> paths, MountTable mounts, IReadOnlyList<LogicalVolume> volumes,
        string? lvmError, bool checkSpace)
    {
        var root = RootMount(paths, mounts);
        var part = SnapshotPlan.Describe([root], volumes, lvmError).Single();
        // Backup rechecks free extents under the lock after cleaning up a snapshot left by an interrupted run.
        if (part.Volume is null || part.Method != SnapshotMethods.Lvm)
        {
            throw new IOException(part.Problem ?? LinuxStrings.CliCarbonioRootFs);
        }

        if (!LogicalVolume.IsActiveClassicOrigin(part.Volume.Attributes))
        {
            throw new IOException(LinuxStrings.CliCarbonioClassic);
        }

        if (checkSpace && part.Problem is not null)
        {
            throw new IOException(part.Problem);
        }

        return part;
    }

    internal static IReadOnlyList<string> ArchiveRoots(IEnumerable<string> paths)
    {
        var entries = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || !Path.Exists(path))
            {
                throw new IOException(LinuxStrings.Format(LinuxStrings.CliCarbonioInvalidPath, path));
            }

            // Include the links under their real parents as well as their targets. This preserves a relocated
            // PGDATA, WAL or message volume when restoring the archive on a freshly installed host.
            string resolved = Resolve("/", path, entries, 0);
            if (resolved == "/" || resolved != Native.ResolvePath(path))
            {
                throw new IOException(LinuxStrings.Format(LinuxStrings.CliCarbonioInvalidPath, path));
            }

            entries.Add(resolved);
        }

        var roots = new List<string>();
        foreach (string entry in entries.OrderBy(s => s.Length).ThenBy(s => s, StringComparer.Ordinal))
        {
            if (!roots.Exists(r => SnapshotPlan.Inside(entry, r)))
            {
                roots.Add(entry);
            }
        }

        return roots;
    }

    private static string Resolve(string parent, string path, HashSet<string> entries, int depth)
    {
        if (depth > 40)
        {
            throw new IOException(LinuxStrings.Format(LinuxStrings.CliCarbonioInvalidPath, path));
        }

        string current = Path.IsPathRooted(path) ? "/" : parent;
        foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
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
            if (new FileInfo(next).LinkTarget is { } target)
            {
                entries.Add(next);
                current = Resolve(current, target, entries, depth + 1);
            }
            else
            {
                current = next;
            }
        }

        return current;
    }

    internal string Output(string path, bool replace)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".tar.gz", StringComparison.Ordinal)
            || Path.GetDirectoryName(path) is not { } parent || !Directory.Exists(parent))
        {
            throw new IOException(LinuxStrings.CliCarbonioOutput);
        }

        string output = Path.Combine(Native.ResolvePath(parent), Path.GetFileName(path));
        if (ArchivePaths.Any(p => SnapshotPlan.Inside(output, p)) || Directory.Exists(output) || new FileInfo(output).LinkTarget is not null)
        {
            throw new IOException(LinuxStrings.CliCarbonioOutput);
        }

        if (!replace && File.Exists(output))
        {
            throw new IOException(LinuxStrings.CliCarbonioExists);
        }

        return output;
    }
}
