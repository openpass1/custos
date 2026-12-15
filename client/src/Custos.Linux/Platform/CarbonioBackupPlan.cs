using System.Security.Cryptography;
using System.Text;
using Custos.Core.Backup;

namespace Custos.Service.Platform;

/// <summary>All archive paths are relative to the root filesystem whose snapshot supplies the entire backup.</summary>
internal sealed record CarbonioBackupPlan(VolumePart Source, IReadOnlyList<string> ArchivePaths, IReadOnlyList<string> MailRoots)
{
    internal string Fingerprint { get; init; } = "";
    internal string OriginUuid { get; init; } = "";
    internal string[] Components { get; init; } = [];
    private string[] DeclaredPaths { get; init; } = [];
    private string[] Topology { get; init; } = [];

    internal static CarbonioBackupPlan Discover(TextWriter report, bool checkSpace, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        report.WriteLine("Carbonio CE / zmhostname + zmprov");
        string server = CarbonioInventory.CheckLocalServer(token);
        report.WriteLine("Carbonio CE / zmvolume");
        var volumes = CarbonioInventory.ReadVolumes(token);
        report.WriteLine("Carbonio CE / dpkg + rpm");
        var packages = CarbonioInventory.ReadPackages(token) ?? throw new IOException(LinuxStrings.CliCarbonioNoTools);
        var databases = CarbonioDatabasePaths.Discover(packages.Keys, volumes, report, token);
        report.WriteLine("LVM / ext4 + XFS");
        List<string> config = ["/opt/zextras", "/etc/zextras", CarbonioPostgresBinding.ServiceDirectory];
        foreach (string path in new[] { "/etc/carbonio", "/var/lib/service-discover" })
        {
            if (Native.Stat(path) is not null)
            {
                config.Add(path);
            }
        }

        var plan = Create(server, volumes, packages, databases, config, Select, StrictLvmSnapshot.OriginUuid);
        token.ThrowIfCancellationRequested();
        report.WriteLine(LinuxStrings.Format(LinuxStrings.CliCarbonioLayoutOk, volumes.Count, databases.Databases.Length,
            plan.ArchivePaths.Count));

        return plan;

        VolumePart Select(IReadOnlyList<string> sources)
        {
            token.ThrowIfCancellationRequested();
            var logicalVolumes = Lvm.List(out string? problem);
            return SelectVolume(sources, MountTable.Read(), logicalVolumes, problem, checkSpace);
        }
    }

    // Hash the *declared* roles before collapsing archive paths. A moved retired store or a new
    // tablespace under /opt/zextras is a change even when GNU tar would use exactly the same roots.
    internal static CarbonioBackupPlan Create(string server, IReadOnlyList<CarbonioVolume> volumes,
        IReadOnlyDictionary<string, string> packages, CarbonioDatabasePaths.Layout databases, IReadOnlyList<string> config,
        Func<IReadOnlyList<string>, VolumePart> select, Func<LogicalVolume, string> uuid)
    {
        if (!volumes.Any(v => v.Current && v.Type == "primaryMessage")
            || volumes.Where(v => v.Current).GroupBy(v => v.Type).Any(g => g.Count() > 1)
            || volumes.Any(v => !Directory.Exists(v.Path))
            || volumes.Select(v => v.Id).Distinct().Count() != volumes.Count)
        {
            throw new IOException(LinuxStrings.CliCarbonioVolumeError);
        }

        string[] mailRoots = [.. volumes.Select(v => Native.ResolvePath(v.Path)).Order(StringComparer.Ordinal)];
        if (mailRoots.Distinct(StringComparer.Ordinal).Count() != mailRoots.Length)
        {
            throw new IOException(LinuxStrings.CliCarbonioVolumeError);
        }

        var components = new SortedSet<string>(StringComparer.Ordinal);
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var volume in volumes)
        {
            string role = FormattableString.Invariant($"{volume.Type} #{volume.Id} ({(volume.Current ? "current" : "old")})");
            Add(role, [volume.Path]);
        }

        Add("Carbonio CE", config);
        Add("MariaDB", databases.MariaDb);
        Add("LDAP", databases.Ldap);
        Add("PostgreSQL", databases.Postgres);
        foreach (string database in databases.Databases)
        {
            components.Add($"PostgreSQL database\t{database}");
        }

        foreach (var package in packages)
        {
            components.Add($"package\t{package.Key}\t{package.Value}");
        }

        var topology = new SortedSet<string>(StringComparer.Ordinal);
        var roots = ArchiveRoots(paths, topology);
        var source = select(roots);
        string origin = uuid(source.Volume!);
        if (string.IsNullOrWhiteSpace(origin))
        {
            throw new IOException(LinuxStrings.CliCarbonioClassic);
        }

        // Stable identity only. Do not bind a plan to free space, a snapshot ID, process IDs,
        // customer files, passwords, database rows or the order in which the vendor lists volumes.
        string[] facts = ["carbonio-ce-v1", server, source.Mount.FileSystem, source.Volume!.FullName, origin,
            databases.PostgresId, databases.PostgresPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            .. components, .. topology];
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', facts))));
        return new CarbonioBackupPlan(source, roots, mailRoots)
        {
            Fingerprint = fingerprint,
            OriginUuid = origin,
            Components = [.. components.Select(c => c.Replace('\t', ' '))],
            DeclaredPaths = [.. paths],
            Topology = [.. topology],
        };

        void Add(string role, IReadOnlyList<string> locations)
        {
            foreach (string path in locations)
            {
                components.Add($"{role}\t{path}");
                paths.Add(path);
            }
        }
    }

    internal void ConfirmLayout(string snapshot, CancellationToken token)
    {
        var current = Discover(TextWriter.Null, checkSpace: false, token);
        if (Fingerprint != current.Fingerprint || Source.Mount != current.Source.Mount)
        {
            throw new IOException(LinuxStrings.CliCarbonioLayoutChanged);
        }

        ConfirmSnapshotPaths(snapshot);
        CarbonioMailLinks.Validate(snapshot, MailRoots, ArchivePaths, token);
    }

    internal void ConfirmSnapshotPaths(string snapshot)
    {
        var topology = new SortedSet<string>(StringComparer.Ordinal);
        var roots = ArchiveRoots(DeclaredPaths, topology, snapshot);
        if (!topology.SetEquals(Topology) || !ArchivePaths.SequenceEqual(roots, StringComparer.Ordinal))
        {
            throw new IOException(LinuxStrings.CliCarbonioLayoutChanged);
        }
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

    internal static IReadOnlyList<string> ArchiveRoots(IEnumerable<string> paths, SortedSet<string>? topology = null,
        string snapshot = "/")
    {
        var entries = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl) || (snapshot == "/" && !Path.Exists(path)))
            {
                throw new IOException(LinuxStrings.Format(LinuxStrings.CliCarbonioInvalidPath, path));
            }

            // Include the links under their real parents as well as their targets. This preserves a relocated
            // PGDATA, WAL or message volume when restoring the archive on a freshly installed host.
            string resolved = Resolve("/", path, entries, 0, topology, snapshot);
            string physical = Path.Combine(snapshot, resolved[1..]);
            if (resolved == "/" || Native.Stat(physical) is not { } stat || (stat.Mode & 0xf000) is not (0x4000 or 0x8000)
                || (snapshot == "/" && resolved != Native.ResolvePath(path)))
            {
                throw new IOException(LinuxStrings.Format(LinuxStrings.CliCarbonioInvalidPath, path));
            }

            topology?.Add(FormattableString.Invariant($"path\t{path}\t{resolved}\t{stat.Mode}\t{stat.Uid}\t{stat.Gid}"));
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

    private static string Resolve(string parent, string path, HashSet<string> entries, int depth,
        SortedSet<string>? topology, string snapshot)
    {
        if (depth > 40)
        {
            throw new IOException(LinuxStrings.Format(LinuxStrings.CliCarbonioInvalidPath, path));
        }

        string current = Path.IsPathRooted(path) ? "/" : parent;
        foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Directory.Exists(Path.Combine(snapshot, current[1..])))
            {
                throw new IOException(LinuxStrings.Format(LinuxStrings.CliCarbonioInvalidPath, path));
            }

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
            if (new FileInfo(Path.Combine(snapshot, next[1..])).LinkTarget is { } target)
            {
                if (target.Any(char.IsControl))
                {
                    throw new IOException(LinuxStrings.Format(LinuxStrings.CliCarbonioInvalidPath, path));
                }

                topology?.Add($"link\t{next}\t{target}");
                entries.Add(next);
                current = Resolve(current, target, entries, depth + 1, topology, snapshot);
            }
            else
            {
                current = next;
            }
        }

        return current;
    }
}
