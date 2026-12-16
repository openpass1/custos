using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Microsoft.Win32.SafeHandles;

namespace Custos.Helper;

/// <summary>One explicitly approved LV, Btrfs subvolume or ZFS dataset per forced SSH key.</summary>
internal sealed record SourcePolicy(string Mount, string Root, string FileSystem, string OriginUuid, long Extents, int TimeoutSeconds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SnapshotScope? Scope { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? DatabaseIds { get; init; }

    private const int ExtendedLimit = 65536;
    internal int ByteLimit => Scope is null ? 16384 : ExtendedLimit;
    internal string[] SelectedRoots => Scope?.Roots ?? [Root];
    internal string RelativeRoot => Path.GetRelativePath(Mount, Root);
    internal string[] RelativeRoots => Scope?.RelativeRoots(Mount) ?? [RelativeRoot];
    internal string[] RelativeExcludes => Scope?.RelativeExcludes(Mount) ?? [];

    // Implicit omissions do not alter the operator's masks recorded in the grant. In particular,
    // even a pre-SQLite key for /var must not see a different export's private work directory.
    internal string[] ArchiveExcludes()
    {
        var masks = new List<string>(RelativeExcludes);
        foreach (string root in SelectedRoots)
        {
            if (SnapshotScope.SqliteWork.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                masks.Add(Path.GetRelativePath(Mount, root + SnapshotScope.SqliteWork[root.Length..]));
            }
        }
        if (Scope is { } scope && SnapshotScope.Sqlite(scope.Engine))
        {
            masks.AddRange(SnapshotScope.SqliteExclusions(scope.RelativeSqliteFiles(Mount)));
        }
        return [.. masks];
    }

    internal static (SourcePolicy Policy, byte[] Hash) Load(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _))
        {
            throw new InvalidDataException();
        }

        using var root = Native.open("/", Native.DirectoryPathFlags);
        using var etc = DirectoryAt(root, "etc");
        using var custos = DirectoryAt(etc, "custos");
        using var policies = DirectoryAt(custos, "helper.d");
        using var entry = Native.openat(policies, id + ".json", Native.NoFollow | Native.PathOnly | Native.CloseOnExec);
        if (entry.IsInvalid || Native.Stat(entry) is not { Uid: 0 } stat || (stat.Mode & 0xffff) != 0x8180) // regular, 0600
        {
            throw new IOException("Invalid policy permissions.");
        }

        using var input = Native.OpenRegularFile(entry, 4096);
        if (input.Length is <= 0 or > ExtendedLimit)
        {
            throw new InvalidDataException();
        }
        byte[] bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1)
        {
            throw new InvalidDataException();
        }
        return (Parse(bytes), SHA256.HashData(bytes));
    }

    private static SafeFileHandle DirectoryAt(SafeFileHandle parent, string name)
    {
        var handle = Native.openat(parent, name, Native.DirectoryPathFlags);
        if (handle.IsInvalid || Native.Stat(handle) is not { Uid: 0 } stat || (stat.Mode & 0x12) != 0)
        {
            handle.Dispose();
            throw new IOException("Untrusted policy directory.");
        }

        return handle;
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 3,
    };

    internal static SourcePolicy Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is <= 0 or > ExtendedLimit)
        {
            throw new InvalidDataException();
        }
        var policy = JsonSerializer.Deserialize<SourcePolicy>(bytes, Options) ?? throw new InvalidDataException();
        policy.Validate();
        return bytes.Length <= policy.ByteLimit ? policy : throw new InvalidDataException();
    }

    internal void Validate()
    {
        static bool Canonical(string path) => path.Length is > 0 and <= 4096 && path.StartsWith('/')
            && !path.Any(char.IsControl) && path == Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        Scope?.Validate(Root);
        if (!Canonical(Mount) || SelectedRoots.Any(path => !Canonical(path) || path == Mount || SnapshotScope.IsSqliteWork(path)
                || !path.StartsWith(Mount == "/" ? "/" : Mount + "/", StringComparison.Ordinal))
            || !ValidOrigin() || TimeoutSeconds is < 10 or > 3600
            || DatabaseIds?.Length != Scope?.Databases.Length
            || DatabaseIds is not null && (!DatabaseIds.All(SnapshotWire.ValidId)
                || DatabaseIds.Distinct(StringComparer.Ordinal).Count() != DatabaseIds.Length))
        {
            throw new InvalidDataException();
        }
    }

    internal bool ValidOrigin() => FileSystem switch
    {
        "ext4" or "xfs" => Extents > 0 && !string.IsNullOrWhiteSpace(OriginUuid),
        "btrfs" => Extents == 0 && Guid.TryParseExact(OriginUuid, "D", out var uuid)
            && uuid != Guid.Empty && uuid.ToString("D") == OriginUuid,
        "zfs" => Extents == 0 && IsZfsGuid(OriginUuid),
        _ => false,
    };

    internal static bool IsZfsGuid(string value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong guid)
        && guid > 0 && value == guid.ToString(CultureInfo.InvariantCulture);

    internal MountEntry CheckMount(MountTable table)
    {
        var mount = table.Of(Root);
        if (mount is not { MountId: > 0 } || mount.MountPoint != Mount || mount.FileSystem != FileSystem
            || FileSystem != "btrfs" && mount.Root != "/"
            || FileSystem == "zfs" && RelativeRoots.Any(path => path == ".zfs" || path.StartsWith(".zfs/", StringComparison.Ordinal))
            || table.Entries.Count(m => m.MountPoint == Mount) != 1)
        {
            throw new IOException("The approved filesystem does not cover the whole root.");
        }
        CheckCoverage(table, mount, SelectedRoots, Scope is not null);
        return mount;
    }

    // Exclusions filter the archive, never the checks for nested or redirected mounts.
    internal static void CheckCoverage(MountTable table, MountEntry source, string[] roots, bool extended)
    {
        var work = table.Of(SnapshotScope.SqliteWork);
        foreach (string root in roots)
        {
            if (SnapshotScope.IsSqliteWork(root))
            {
                throw new InvalidDataException();
            }
            if (table.Of(root) != source || table.Below(root).Any())
            {
                throw CoverageError(extended);
            }
            // A second mount of the same volume can expose the private tree under an alias
            // which the canonical tar mask would not catch. Refuse an overlapping alias.
            if (work is not null && work != source && work.Major == source.Major && work.Minor == source.Minor)
            {
                string path = OnDisk(source, root);
                string hidden = OnDisk(work, SnapshotScope.SqliteWork);
                if (path.Equals(hidden, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(hidden + "/", StringComparison.OrdinalIgnoreCase)
                    || hidden.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("An alternate mount exposes private Helper data.");
                }
            }
        }

        static string OnDisk(MountEntry mount, string path) =>
            Path.GetFullPath(Path.GetRelativePath(mount.MountPoint, path), mount.Root);
    }

    internal static IOException CoverageError(bool extended) => extended
        ? new IOException("Select directories on a single snapshot volume without nested volumes.")
            { Data = { [typeof(SnapshotStatus)] = SnapshotStatus.MixedVolumes } }
        : new IOException("The approved filesystem does not cover the whole root.");

    internal MountEntry CheckLive()
    {
        foreach (string root in SelectedRoots)
        {
            CheckDirectory("/", root[1..]);
        }
        return CheckMount(ReadMounts());
    }

    internal static MountTable ReadMounts() => new([.. File.ReadLines("/proc/self/mountinfo").Select(line =>
        MountTable.Parse(line) ?? throw new IOException("Cannot verify mounts."))]);

    // Reject links in every component of the chosen directory in both views. The private snapshot
    // is read-only. Links within the tree are preserved by tar without following them.
    internal static void CheckDirectory(string view, string relative)
    {
        string path = view;
        foreach (string part in relative.Split('/'))
        {
            path = Path.Combine(path, part);
            if (Native.Stat(path) is not { } stat || (stat.Mode & 0xf000) != 0x4000)
            {
                throw new IOException("Cannot verify the source directory.");
            }
        }
    }
}
