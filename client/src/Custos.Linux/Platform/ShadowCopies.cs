using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Text;

namespace Custos.Service.Platform;

/// <summary>
/// The Linux counterpart of the shadow copies of Windows: a snapshot of every volume the sources lie on that can have
/// one (an LVM logical volume with free room in its group, a btrfs subvolume, a ZFS dataset), all made one right after
/// the other, and one read-only view of them in <see cref="DataFolders.Snapshots"/>/&lt;id&gt;/view that looks like
/// the real tree: the sources are read from <c>view + path</c>. A volume without a snapshot is put into the view as it
/// is (read-only), and the run gets a warning naming it. The engine rejects such a view before reading any sources
/// when the task requires snapshots.
/// </summary>
/// <remarks>
/// <para>An LVM snapshot keeps the old blocks of what changes while it exists in the free room of the volume group; if
/// the changes outgrow it the snapshot becomes invalid and what was read from it cannot be trusted: <see cref="ISnapshotSet.Verify"/>
/// fails the run then. How much room the snapshots took is kept (<see cref="DataFolders.SnapshotUsageFile"/>), so that
/// <see cref="SnapshotCheck"/> can warn before it runs out.</para>
/// <para>Snapshots outlive the process: what is made is written to a file first, and whatever a crash left is removed
/// when the service starts again (LVM snapshots also carry the tag «custos»). The service runs in its own mount
/// namespace (PrivateMounts= of its unit), so nobody else sees the view, and it dies with the process.</para>
/// </remarks>
internal sealed class ShadowCopies(string pendingFile)
{
    /// <summary>Names of the snapshots of btrfs subvolumes, made at the top of the subvolume:
    /// "/.custos-snap-1a2b3c4d-0".</summary>
    internal const string BtrfsPrefix = ".custos-snap-";

    private const string ZfsPrefix = "custos-snap-";

    private readonly Lock _fileLock = new();

    public ISnapshotSet Create(IReadOnlyCollection<string> paths)
    {
        var table = MountTable.Read();
        foreach (string path in paths)
        {
            if (table.Of(path) is null)
            {
                throw new BackupException(LinuxStrings.Format(LinuxStrings.ReasonNoMount, path));
            }
        }

        var mounts = SnapshotPlan.Involved(paths, table);
        string? lvmProblem = null;
        var volumes = mounts.Any(m => m.FileSystem is not ("btrfs" or "zfs")) ? Lvm.List(out lvmProblem) : [];
        var parts = SnapshotPlan.Describe(mounts, volumes, lvmProblem);
        if (!parts.Exists(p => p.CanSnapshot))
        {
            throw new BackupException(Reasons(parts.Select(p => (p.Mount.MountPoint, p.Problem!))));
        }

        string id = Guid.NewGuid().ToString("N")[..8];
        var set = new Set(this, id, [.. paths.Select(p => MountTable.Trim(Path.GetFullPath(p)))]);
        try
        {
            set.Build(parts, table);
            return set;
        }
        catch
        {
            set.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Removes what a run that never ended left behind: the view and its mounts, the snapshots it made (from the file
    /// and, for LVM, by the tag), and the shares of network folders still mounted.
    /// </summary>
    public int DeleteLeftovers()
    {
        SmbSession.UnmountLeftovers();
        UnmountBelow(DataFolders.Snapshots);
        List<(string Kind, string Value)> pending;
        lock (_fileLock)
        {
            pending = File.Exists(pendingFile) ? [.. File.ReadAllLines(pendingFile).Select(ParseLine).OfType<(string, string)>()] : [];
        }

        int count = 0;
        foreach (var (kind, value) in pending)
        {
            if (Remove(kind, value))
            {
                count += kind == "dir" ? 0 : 1;
                Forget(kind, value);
            }
        }

        if (Lvm.Installed)
        {
            foreach (string leftover in Lvm.Leftovers())
            {
                count += Lvm.Remove(leftover) ? 1 : 0;
            }
        }

        return count;
    }

    /// <summary>The path of the real tree a path inside a view stands for ("/var/lib/custos/snapshots/1a2b3c4d/view/home/a"
    /// → "/home/a"); any other path as it is.</summary>
    public static string Original(string readPath)
    {
        string root = DataFolders.Snapshots + "/";
        if (!readPath.StartsWith(root, StringComparison.Ordinal))
        {
            return readPath;
        }

        string rest = readPath[root.Length..];
        int slash = rest.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0 || !rest.AsSpan(slash).StartsWith("/view", StringComparison.Ordinal))
        {
            return readPath;
        }

        string inView = rest[(slash + "/view".Length)..];
        return inView.Length == 0 ? "/" : inView.StartsWith('/') ? inView : readPath;
    }

    /// <summary>"/: reason; /home: reason", for a run that gets no snapshot at all.</summary>
    internal static string Reasons(IEnumerable<(string MountPoint, string Reason)> problems) =>
        string.Join("; ", problems.Select(p => $"{p.MountPoint}: {p.Reason.TrimEnd('.')}"));

    /// <summary>The files of the snapshots of the last runs, per logical volume.</summary>
    internal static Dictionary<string, SnapshotUsage> ReadUsage()
    {
        try
        {
            if (File.Exists(DataFolders.SnapshotUsageFile))
            {
                return JsonSerializer.Deserialize(File.ReadAllText(DataFolders.SnapshotUsageFile), LinuxJsonContext.Default.DictionaryStringSnapshotUsage)
                    ?? new Dictionary<string, SnapshotUsage>(StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Started over.
        }

        return new Dictionary<string, SnapshotUsage>(StringComparer.Ordinal);
    }

    private static void SaveUsage(IReadOnlyDictionary<string, SnapshotUsage> latest)
    {
        if (latest.Count == 0)
        {
            return;
        }

        try
        {
            var all = ReadUsage();
            foreach (var (volume, usage) in latest)
            {
                all[volume] = usage;
            }

            string temporary = DataFolders.SnapshotUsageFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(all, LinuxJsonContext.Default.DictionaryStringSnapshotUsage));
            File.Move(temporary, DataFolders.SnapshotUsageFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only the warnings lose a measurement.
        }
    }

    /// <summary>Unmounts everything mounted below a folder (not the folder itself), the deepest first.</summary>
    internal static bool UnmountBelow(string folder)
    {
        bool clean = true;
        foreach (var mount in MountTable.Read().Below(folder).Reverse())
        {
            clean &= Unmount(mount.MountPoint);
        }

        return clean;
    }

    private static bool Unmount(string mountPoint)
    {
        if (Tool.Run("umount", [mountPoint], TimeSpan.FromMinutes(2)).ExitCode == 0)
        {
            return true;
        }

        // Still in use (a process left a file open): detached now, gone once it is closed.
        return Tool.Run("umount", ["-l", mountPoint], TimeSpan.FromMinutes(1)).ExitCode == 0;
    }

    private static (string Kind, string Value)? ParseLine(string line)
    {
        int tab = line.IndexOf('\t', StringComparison.Ordinal);
        return tab > 0 && tab < line.Length - 1 ? (line[..tab], line[(tab + 1)..]) : null;
    }

    /// <summary>Removes one thing a run made; true when it is gone.</summary>
    private static bool Remove(string kind, string value)
    {
        switch (kind)
        {
            case "lvm":
                return Lvm.Remove(value);
            case "btrfs":
                if (!Directory.Exists(value))
                {
                    return true;
                }

                var (code, output) = Tool.Run("btrfs", ["subvolume", "delete", value], TimeSpan.FromMinutes(5));
                return code == 0 || !Directory.Exists(value) || output.Contains("No such file", StringComparison.Ordinal);
            case "zfs":
                var (zfsCode, zfsOutput) = Tool.Run("zfs", ["destroy", value], TimeSpan.FromMinutes(5));
                return zfsCode == 0 || zfsOutput.Contains("could not find", StringComparison.OrdinalIgnoreCase)
                    || zfsOutput.Contains("does not exist", StringComparison.OrdinalIgnoreCase);
            case "dir":
                return RemoveEmptyTree(value);
            default:
                return true;
        }
    }

    /// <summary>Removes a folder of a view with the empty folders in it, never anything else: nothing is deleted while
    /// anything is still mounted there.</summary>
    private static bool RemoveEmptyTree(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return true;
        }

        var table = MountTable.Read();
        if (table.At(folder) is not null || table.Below(folder).Any())
        {
            return false;
        }

        try
        {
            var folders = Directory.EnumerateDirectories(folder, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = 0,
                IgnoreInaccessible = true,
            }).OrderByDescending(f => f.Length).ToList();
            foreach (string inner in folders)
            {
                TryDeleteEmpty(inner);
            }

            TryDeleteEmpty(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return !Directory.Exists(folder);
    }

    private static void TryDeleteEmpty(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not empty or not ours: left as it is.
        }
    }

    private void Remember(string kind, string value)
    {
        lock (_fileLock)
        {
            File.AppendAllLines(pendingFile, [kind + "\t" + value]);
        }
    }

    private void Forget(string kind, string value)
    {
        lock (_fileLock)
        {
            if (!File.Exists(pendingFile))
            {
                return;
            }

            string line = kind + "\t" + value;
            var left = File.ReadAllLines(pendingFile).Where(l => l.Length > 0 && l != line).ToList();
            if (left.Count == 0)
            {
                File.Delete(pendingFile);
            }
            else
            {
                File.WriteAllLines(pendingFile, left);
            }
        }
    }

    /// <summary>The private mount of the snapshots folder: what is mounted below it never spreads to the rest of the
    /// system and the other way round, whatever the propagation of "/" is.</summary>
    private static void MakePrivateRoot()
    {
        if (MountTable.Read().At(DataFolders.Snapshots) is null)
        {
            Mount(["--bind", DataFolders.Snapshots, DataFolders.Snapshots]);
        }

        Mount(["--make-private", DataFolders.Snapshots]);
    }

    private static void Mount(string[] arguments)
    {
        var (code, output) = Tool.Run("mount", arguments, TimeSpan.FromMinutes(2));
        if (code != 0)
        {
            throw new BackupException(LinuxStrings.Format(LinuxStrings.ReasonMountFailed, Tool.Reason(output, "mount", code)));
        }
    }

    /// <summary>XFS must accept a duplicate UUID. Permit log replay on the disposable COW volume:
    /// norecovery can hide recent files and even leave directories unreadable after a busy snapshot.</summary>
    internal static string MountOptions(string fileSystem) => fileSystem == "xfs" ? "ro,nouuid" : "ro";

    internal static bool ActiveSnapshot(LogicalVolume? volume, bool thin) =>
        volume is { Major: >= 0, Minor: >= 0, Attributes.Length: >= 5 }
        && volume.Attributes[4] == 'a' && (thin ? volume.IsThin : volume.IsSnapshot)
        && (volume.Attributes.Length < 9 || volume.Attributes[8] == '-');

    // Missing or malformed output from lvs is not a measurement of zero.
    internal static bool HasRoom(double? usedPercent) => usedPercent is >= 0 and < 100;

    internal static bool MatchesSnapshot(MountEntry? actual, VolumePart part, string snapshot, LogicalVolume? lv) =>
        actual is { MountId: > 0 } && actual.FileSystem == part.Mount.FileSystem && (part.Method switch
        {
            SnapshotMethods.Btrfs => actual.Root.EndsWith("/" + Path.GetFileName(snapshot), StringComparison.Ordinal),
            SnapshotMethods.Zfs => actual.Source == snapshot && actual.Root == "/",
            SnapshotMethods.Lvm => lv is not null && actual.Major == lv.Major && actual.Minor == lv.Minor
                && actual.Root == part.Mount.Root,
            _ => false,
        });

    /// <summary>
    /// The subvolumes inside a btrfs mount that are not mounted on their own (those of Docker, of snapper): a snapshot
    /// has only empty folders in their place. Those inside the sources are put into the view as they are. «list -o»
    /// gives the subvolumes right inside the mounted one, the outermost: a bind mount has the ones inside them too.
    /// </summary>
    internal static string ListSubvolumes(MountEntry mount)
    {
        var (code, said) = Tool.Run("btrfs", ["subvolume", "list", "-o", mount.MountPoint], out string output, TimeSpan.FromMinutes(1));
        if (code != 0)
        {
            throw new BackupException(LinuxStrings.Format(LinuxStrings.ReasonBtrfsList, mount.MountPoint) + ": " + Tool.Reason(said, "btrfs", code));
        }

        return output;
    }

    internal static string NestedNote(IReadOnlyList<string> nested) =>
        LinuxStrings.Format(LinuxStrings.NestedSubvolumes, nested.Count, nested[0]);

    /// <summary>The parsing of <see cref="ListSubvolumes"/>: lines
    /// "ID 258 gen 31 top level 256 path @/var/lib/docker/btrfs/subvolumes/x". The path is from the top of the file
    /// system ("&lt;FS_TREE&gt;/" in front with -a); versions of btrfs-progs give the ones below the mounted subvolume
    /// from there instead ("var/lib/docker/…"), which is taken as is.</summary>
    internal static List<string> NestedSubvolumes(string listing, MountEntry mount, MountTable table, IReadOnlyList<string> sources)
    {
        string root = mount.Root.Trim('/');
        var found = new List<string>();
        foreach (string line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int at = line.IndexOf(" path ", StringComparison.Ordinal);
            int afterId = line.Length > 3 ? line.IndexOf(' ', 3) : -1;
            if (!line.StartsWith("ID ", StringComparison.Ordinal) || afterId <= 3 || at < afterId
                || !ulong.TryParse(line.AsSpan(3, afterId - 3), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                // An unrecognised listing must not turn a non-recursive snapshot into an apparently complete one.
                throw new BackupException(LinuxStrings.Format(LinuxStrings.ReasonBtrfsList, mount.MountPoint));
            }

            string path = line[(at + " path ".Length)..];
            if (path.StartsWith("<FS_TREE>/", StringComparison.Ordinal))
            {
                path = path["<FS_TREE>/".Length..];
            }

            if (path.Split('/').Any(piece => piece is "" or "." or "..") || path.Contains('\uFFFD', StringComparison.Ordinal))
            {
                throw new BackupException(LinuxStrings.Format(LinuxStrings.ReasonBtrfsList, mount.MountPoint));
            }

            string inMount = root.Length == 0 || path == root ? path[root.Length..]
                : path.StartsWith(root + "/", StringComparison.Ordinal) ? path[(root.Length + 1)..]
                : path;
            if (inMount.Length == 0)
            {
                continue;
            }

            string location = (mount.MountPoint == "/" ? string.Empty : mount.MountPoint) + "/" + inMount;
            if (location.Contains("/" + BtrfsPrefix, StringComparison.Ordinal)
                || table.Of(location) != mount
                || !sources.Any(s => SnapshotPlan.Inside(location, s) || SnapshotPlan.Inside(s, location)))
            {
                continue;
            }

            found.Add(location);
        }

        found.Sort(StringComparer.Ordinal);
        var outermost = new List<string>();
        foreach (string location in found)
        {
            if (!outermost.Exists(o => SnapshotPlan.Inside(location, o)))
            {
                outermost.Add(location);
            }
        }

        return outermost;
    }

    /// <summary>The snapshots of one run and their view.</summary>
    private sealed class Set(ShadowCopies owner, string id, IReadOnlyList<string> sources) : ISnapshotSet
    {
        private readonly string _root = Path.Combine(DataFolders.Snapshots, id);
        private readonly List<string> _notes = [];
        private readonly List<string> _made = [];
        private readonly List<(string Kind, string Value)> _snapshots = [];
        private readonly List<LvmSnapshot> _lvm = [];
        private readonly Dictionary<VolumePart, List<string>> _nested = [];
        private readonly List<string> _boundSubvolumes = [];
        private readonly List<MountEntry> _mounted = [];
        private readonly HashSet<string> _inView = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _devices = new(StringComparer.Ordinal);
        private bool _disposed;
        private int _counter;

        private string View => _root + "/view";

        public string? Description => _made.Count == 0 ? null : string.Join(", ", _made);

        public IReadOnlyList<string> Notes => _notes;

        public string Map(string path) => BackupEngine.IsNetworkPath(path) ? path : View + MountTable.Trim(Path.GetFullPath(path));

        public void Build(List<VolumePart> parts, MountTable table)
        {
            owner.Remember("dir", _root);
            Directory.CreateDirectory(DataFolders.Snapshots);
            MakePrivateRoot();
            Directory.CreateDirectory(View, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // First all the snapshots, one right after the other, so that the volumes are taken at about the same moment.
            var taken = new Dictionary<VolumePart, string>();
            var failed = new Dictionary<VolumePart, string>();
            foreach (var part in parts.Where(p => p.CanSnapshot))
            {
                try
                {
                    if (part.Method == SnapshotMethods.Btrfs)
                    {
                        _nested[part] = NestedSubvolumes(ListSubvolumes(part.Mount), part.Mount, table, sources);
                    }

                    taken[part] = Take(part);
                }
                catch (BackupException ex)
                {
                    failed[part] = ex.Message;
                }
            }

            // Then the view, the outer volumes before the ones mounted inside them.
            foreach (var part in parts)
            {
                string target = Target(part.Mount.MountPoint);
                if (taken.TryGetValue(part, out string? snapshot))
                {
                    try
                    {
                        MountSnapshot(part, snapshot, target, table);
                        _made.Add(Kind(part.Method) + " " + part.Mount.MountPoint);
                        continue;
                    }
                    catch (BackupException ex)
                    {
                        // Never stack a live fallback on top of a partially mounted snapshot.
                        if (MountTable.Read().At(target) is not null)
                        {
                            throw;
                        }

                        failed[part] = ex.Message;
                    }
                }

                BindLive(part.Mount.MountPoint, target);
                _notes.Add(SnapshotPlan.Note(part.Name, part.Problem ?? failed.GetValueOrDefault(part) ?? "?"));
            }

            if (_made.Count == 0)
            {
                throw new BackupException(Reasons(parts.Select(p => (p.Mount.MountPoint, p.Problem ?? failed.GetValueOrDefault(p) ?? "?"))));
            }

            var mounted = MountTable.Read();
            foreach (var part in parts)
            {
                string path = part.Mount.MountPoint;
                var actual = mounted.At(View + (path == "/" ? "" : path));
                if (actual is null || (taken.TryGetValue(part, out string? snapshot) && !failed.ContainsKey(part)
                    && !MatchesSnapshot(actual, part, snapshot, _lvm.Find(l => l.Device == snapshot)?.Volume)))
                {
                    throw new BackupException(Messages.Format(Messages.SnapshotLost, path));
                }

                _mounted.Add(actual);
            }

            foreach (string location in _boundSubvolumes)
            {
                if (mounted.At(View + location) is not { MountId: > 0, FileSystem: "btrfs" } bound)
                {
                    throw new BackupException(Messages.Format(Messages.SnapshotLost, location));
                }

                _mounted.Add(bound);
            }

            foreach (string source in sources)
            {
                // An absolute symlink in a source's own path could otherwise escape the view.
                if (!SnapshotPlan.Inside(Native.ResolvePath(Map(source)), View))
                {
                    throw new BackupException(Messages.Format(Messages.SnapshotPathUncovered, source));
                }
            }
        }

        public string? Verify()
        {
            var mounted = MountTable.Read();
            foreach (var view in _mounted)
            {
                if (mounted.At(view.MountPoint) != view)
                {
                    return Messages.Format(Messages.SnapshotLost, Original(view.MountPoint));
                }
            }

            foreach (var snapshot in _lvm.Where(s => s.InUse))
            {
                var now = Lvm.Get(snapshot.Group, snapshot.Name);
                if (now is { IsInvalid: true })
                {
                    snapshot.Overflowed = true;
                    return LinuxStrings.Format(LinuxStrings.SnapshotOverflowed, snapshot.MountPoint, Sizes.Format(snapshot.Bytes), snapshot.Group);
                }

                if (!ActiveSnapshot(now, snapshot.Thin) || now!.Major != snapshot.Volume.Major || now.Minor != snapshot.Volume.Minor)
                {
                    return Messages.Format(Messages.SnapshotLost, snapshot.MountPoint);
                }

                if (!snapshot.Thin)
                {
                    double? percent = Lvm.UsedPercent(now.FullName);
                    if (percent >= 100)
                    {
                        snapshot.Overflowed = true;
                        return LinuxStrings.Format(LinuxStrings.SnapshotOverflowed, snapshot.MountPoint, Sizes.Format(snapshot.Bytes), snapshot.Group);
                    }

                    if (!HasRoom(percent))
                    {
                        return Messages.Format(Messages.SnapshotLost, snapshot.MountPoint);
                    }
                }
            }

            return null;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            var usage = new Dictionary<string, SnapshotUsage>(StringComparer.Ordinal);
            foreach (var snapshot in _lvm.Where(s => !s.Thin && s.InUse))
            {
                var now = Lvm.Get(snapshot.Group, snapshot.Name);
                bool overflowed = snapshot.Overflowed || now is { IsInvalid: true };
                double? measured = overflowed ? 100 : Lvm.UsedPercent(snapshot.Group + "/" + snapshot.Name);
                if (!HasRoom(measured) && measured != 100)
                {
                    continue;
                }

                double percent = measured!.Value;
                usage[snapshot.Origin] = new SnapshotUsage
                {
                    Size = snapshot.Bytes,
                    Used = (long)(snapshot.Bytes * percent / 100),
                    Overflowed = overflowed || percent >= 100,
                    At = DateTimeOffset.UtcNow,
                };
            }

            SaveUsage(usage);
            UnmountBelow(_root);
            foreach (var (kind, value) in _snapshots.AsEnumerable().Reverse())
            {
                if (Remove(kind, value))
                {
                    owner.Forget(kind, value);
                }
            }

            if (RemoveEmptyTree(_root))
            {
                owner.Forget("dir", _root);
            }
        }

        /// <summary>Makes the snapshot of one volume: its device (LVM), its folder (btrfs) or its name (ZFS).</summary>
        private string Take(VolumePart part)
        {
            int number = _counter++;
            switch (part.Method)
            {
                case SnapshotMethods.Lvm:
                {
                    var volume = part.Volume!;
                    if (_lvm.Find(s => s.Origin == volume.FullName) is { } existing)
                    {
                        return existing.Device;
                    }

                    string name = $"{Lvm.SnapshotPrefix}{id}-{number}";
                    Track("lvm", volume.Group + "/" + name);
                    if ((volume.IsThin ? Lvm.CreateThinSnapshot(volume, name) : Lvm.CreateSnapshot(volume, name, part.Extents)) is { } problem)
                    {
                        throw new BackupException(problem);
                    }

                    var made = Lvm.Get(volume.Group, name);
                    if (!ActiveSnapshot(made, volume.IsThin))
                    {
                        throw new BackupException(Messages.Format(Messages.SnapshotLost, part.Mount.MountPoint));
                    }

                    string device = made!.Path ?? $"/dev/{volume.Group}/{name}";
                    _lvm.Add(new LvmSnapshot(made, volume.FullName, device, part.Mount.MountPoint, part.Extents * volume.ExtentSize));
                    return device;
                }

                case SnapshotMethods.Btrfs:
                {
                    var (isSubvolume, output) = Tool.Run("btrfs", ["subvolume", "show", part.Mount.MountPoint], TimeSpan.FromMinutes(1));
                    if (isSubvolume != 0)
                    {
                        throw new BackupException(LinuxStrings.Format(LinuxStrings.ReasonNotSubvolume, Tool.Reason(output, "btrfs", isSubvolume)));
                    }

                    string path = (part.Mount.MountPoint == "/" ? string.Empty : part.Mount.MountPoint) + "/" + BtrfsPrefix + id + "-" + number.ToString(CultureInfo.InvariantCulture);
                    Track("btrfs", path);
                    var (code, said) = Tool.Run("btrfs", ["subvolume", "snapshot", "-r", part.Mount.MountPoint, path], TimeSpan.FromMinutes(5));
                    return code == 0 ? path : throw new BackupException(Tool.Reason(said, "btrfs", code));
                }

                default:
                {
                    string name = part.Mount.Source + "@" + ZfsPrefix + id + "-" + number.ToString(CultureInfo.InvariantCulture);
                    Track("zfs", name);
                    var (code, said) = Tool.Run("zfs", ["snapshot", name], TimeSpan.FromMinutes(5));
                    return code == 0 ? name : throw new BackupException(Tool.Reason(said, "zfs", code));
                }
            }
        }

        /// <summary>Puts a snapshot into the view, reporting all live subtrees separately.</summary>
        private void MountSnapshot(VolumePart part, string snapshot, string target, MountTable table)
        {
            switch (part.Method)
            {
                case SnapshotMethods.Lvm:
                {
                    if (!_devices.TryGetValue(snapshot, out string? mounted))
                    {
                        mounted = _root + "/d" + _devices.Count.ToString(CultureInfo.InvariantCulture);
                        Directory.CreateDirectory(mounted);
                        Mount(["-t", part.Mount.FileSystem, "-o", MountOptions(part.Mount.FileSystem), snapshot, mounted]);
                        _devices[snapshot] = mounted;
                    }

                    string inside = part.Mount.Root == "/" ? mounted : mounted + part.Mount.Root;
                    Bind(inside, target, readOnly: true);
                    _lvm.First(l => l.Device == snapshot).InUse = true;
                    break;
                }

                case SnapshotMethods.Btrfs:
                {
                    var nested = NestedSubvolumes(ListSubvolumes(part.Mount), part.Mount, table, sources);
                    if (!nested.SequenceEqual(_nested[part], StringComparer.Ordinal))
                    {
                        throw new BackupException(LinuxStrings.Format(LinuxStrings.ReasonBtrfsList, part.Mount.MountPoint));
                    }

                    Bind(snapshot, target, readOnly: true);
                    if (nested.Count > 0)
                    {
                        _notes.Add(NestedNote(nested));
                        foreach (string location in nested)
                        {
                            Bind(location, View + location, readOnly: true);
                            _boundSubvolumes.Add(location);
                        }
                    }

                    break;
                }

                default:
                    Mount(["-t", "zfs", "-o", "ro", snapshot, target]);
                    break;
            }
        }

        private static void BindLive(string mountPoint, string target) => Bind(mountPoint, target, readOnly: true);

        private static void Bind(string source, string target, bool readOnly)
        {
            if (Native.ResolvePath(target) != target)
            {
                throw new BackupException(Messages.Format(Messages.SnapshotPathUncovered, Original(target)));
            }

            Mount(["--bind", source, target]);
            // A bind of a shared mount (often "/") joins its peer group even below a private directory.
            // Isolate the bind itself before attaching child snapshots or they can cover the live source.
            Mount(["--make-private", target]);
            if (readOnly)
            {
                // Read-only in two steps: older mount tools ignore "ro" on a bind.
                Mount(["-o", "remount,bind,ro", target]);
            }
        }

        /// <summary>Where a mount point is in the view; a folder of a volume already there must exist in it.</summary>
        private string Target(string mountPoint)
        {
            string target = mountPoint == "/" ? View : View + mountPoint;
            bool coveredByView = _inView.Any(m => m != mountPoint && SnapshotPlan.Inside(mountPoint, m));
            _inView.Add(mountPoint);
            if (Directory.Exists(target))
            {
                return target;
            }

            if (coveredByView)
            {
                throw new BackupException(LinuxStrings.Format(LinuxStrings.ReasonNoFolder, mountPoint));
            }

            Directory.CreateDirectory(target);
            return target;
        }

        private void Track(string kind, string value)
        {
            owner.Remember(kind, value);
            _snapshots.Add((kind, value));
        }

        private static string Kind(string method) => method switch
        {
            SnapshotMethods.Lvm => "LVM",
            SnapshotMethods.Zfs => "ZFS",
            _ => method,
        };
    }

    /// <summary>An LVM snapshot of a run.</summary>
    private sealed record LvmSnapshot(LogicalVolume Volume, string Origin, string Device, string MountPoint, long Bytes)
    {
        public string Group => Volume.Group;
        public string Name => Volume.Name;
        public bool Thin => Volume.IsThin;
        public bool InUse { get; set; }
        public bool Overflowed { get; set; }
    }
}

/// <summary>How much room the LVM snapshot of one volume took in the last run.</summary>
internal sealed class SnapshotUsage
{
    /// <summary>Its size.</summary>
    public long Size { get; set; }

    /// <summary>What the changes made during the run took of it.</summary>
    public long Used { get; set; }

    /// <summary>It ran out of room.</summary>
    public bool Overflowed { get; set; }

    public DateTimeOffset At { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(Dictionary<string, SnapshotUsage>))]
internal sealed partial class LinuxJsonContext : JsonSerializerContext;
