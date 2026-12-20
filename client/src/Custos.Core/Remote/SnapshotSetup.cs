using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Custos.Core.Remote;

/// <summary>Metadata for one pinned permission only. The receiver still needs an independent user decision.</summary>
public sealed record SnapshotSourceInfo(string Root, string Mount, string FileSystem, string PolicySha256, int TimeoutSeconds, long Extents)
{
    public string RelativeRoot => Root[(Mount == "/" ? 1 : Mount.Length + 1)..];
    public string Method => FileSystem is "ext4" or "xfs" ? "lvm" : FileSystem;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SnapshotScope? Scope { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? DatabaseIds { get; init; }

    // Both the SSH reply and the local pin are deserialized anew on each check.
    public bool Equals(SnapshotSourceInfo? other) => other is not null && Root == other.Root && Mount == other.Mount
        && FileSystem == other.FileSystem && PolicySha256 == other.PolicySha256 && TimeoutSeconds == other.TimeoutSeconds
        && Extents == other.Extents && (Scope is null ? other.Scope is null : Scope.SameAs(other.Scope))
        && (DatabaseIds is null ? other.DatabaseIds is null
            : other.DatabaseIds is not null && DatabaseIds.SequenceEqual(other.DatabaseIds, StringComparer.Ordinal));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(HashCode.Combine(Root, Mount, FileSystem, PolicySha256, TimeoutSeconds, Extents));
        if (Scope is { } scope)
        {
            hash.Add(scope.Engine);
            hash.Add(scope.Port);
            foreach (string value in scope.Roots) hash.Add(value);
            foreach (string value in scope.Excludes) hash.Add(value);
            foreach (string value in scope.Databases) hash.Add(value);
        }
        if (DatabaseIds is not null)
        {
            foreach (string id in DatabaseIds) hash.Add(id);
        }
        return hash.ToHashCode();
    }
}

/// <summary>Trusted installation block embedded in the executor, never received from an SSH peer.</summary>
public static class SnapshotSetup
{
    public const string InfoCommand = "snapshot-info-v2";
    public const int InfoLimit = 65536;
    internal static int InfoLimitFor(SnapshotScope? scope) => scope is null ? 16384 : InfoLimit;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string LoginName(string grantId)
    {
        if (grantId is not { Length: 32 } || !Guid.TryParseExact(grantId, "N", out var id)
            || id == Guid.Empty || grantId != id.ToString("N"))
        {
            throw new ArgumentException("Expected a new lowercase grant id.", nameof(grantId));
        }
        return "custos2-" + grantId[..23];
    }

    public static string InstallBlock(string grantId, string publicKeyLine, string root, string signingKeySha256,
        string release, bool offline, int reserveMiB = 1024, int timeoutSeconds = 1800, SnapshotScope? scope = null)
    {
        if (CustosEdition.IsLegacy)
        {
            throw new PlatformNotSupportedException();
        }
        _ = LoginName(grantId);
        if (!IsPath(root) || root == "/" || SnapshotScope.IsSqliteWork(root) || !HexHash(signingKeySha256)
            || !ValidRelease(release) || reserveMiB is < 16 or > 1048576 || timeoutSeconds is < 10 or > 3600)
        {
            throw new ArgumentException("Invalid snapshot installation settings.");
        }
        scope?.Validate(root);
        string selection = scope?.Encode() ?? Convert.ToBase64String(StrictUtf8.GetBytes(root));
        string blob = PublicKeyBlob(publicKeyLine);
        using var stream = typeof(SnapshotSetup).Assembly.GetManifestResourceStream("Custos.Core.snapshot-install.py")
            ?? throw new InvalidOperationException("The snapshot installer is unavailable.");
        using var reader = new StreamReader(stream, StrictUtf8);
        string installer = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        const string end = "CUSTOS_SNAPSHOT_INSTALL_EOF";
        if (installer.Length == 0 || installer.Split('\n').Contains(end, StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Invalid snapshot installer resource.");
        }
        // Only canonical tokens can reach the shell. In particular neither an SSH comment
        // nor the user's path can terminate the quoted block or form a shell argument.
        string settings = string.Join(' ', grantId, blob, selection,
            signingKeySha256.ToLowerInvariant(), release, offline ? "offline" : "github",
            reserveMiB.ToString(CultureInfo.InvariantCulture), timeoutSeconds.ToString(CultureInfo.InvariantCulture));
        return "/usr/bin/sudo /usr/bin/env -i PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C /usr/bin/python3 -I -S - "
            + settings + " <<'" + end + "'\n" + installer + "\n" + end + "\n";
    }

    public static SnapshotSourceInfo ParseInfo(ReadOnlySpan<byte> data, string grantId, string root, SnapshotScope? scope = null)
    {
#if CUSTOS_LEGACY
        throw new PlatformNotSupportedException();
#else
        _ = LoginName(grantId);
        if (data.IsEmpty || data.Length > InfoLimitFor(scope))
        {
            throw new InvalidDataException();
        }
        Reply? info;
        try
        {
            // Separate schemas also reject explicit null extensions on an original v2 connection.
            info = scope is null ? JsonSerializer.Deserialize<Reply>(data, Options)
                : JsonSerializer.Deserialize<ExtendedReply>(data, Options);
        }
        catch (JsonException)
        {
            throw new InvalidDataException();
        }
        if (info is not { TimeoutSeconds: >= 10 and <= 3600 } || info.Protocol != (scope is null ? 2 : 3)
            || info.GrantId != grantId
            || !IsPath(root) || SnapshotScope.IsSqliteWork(root) || info.Root != root || !IsPath(info.Mount) || info.Mount == root
            || info.Mount != "/" && !root.StartsWith(info.Mount + "/", StringComparison.Ordinal)
            || !HexHash(info.PolicySha256) || info.PolicySha256.Any(char.IsLower)
            || !(info.FileSystem switch
            {
                "ext4" or "xfs" => info.Extents > 0,
                "btrfs" or "zfs" => info.Extents == 0,
                _ => false,
            }))
        {
            throw new InvalidDataException();
        }
        var source = new SnapshotSourceInfo(root, info.Mount, info.FileSystem, info.PolicySha256, info.TimeoutSeconds, info.Extents);
        if (scope is null)
        {
            return source;
        }
        scope.Validate(root);
        if (info is not ExtendedReply { DatabaseIds: not null } extended || !scope.SameAs(extended.Scope)
            || info.Mount != "/" && scope.Roots.Any(path => !path.StartsWith(info.Mount + "/", StringComparison.Ordinal))
            || extended.DatabaseIds.Length != scope.Databases.Length
            || !extended.DatabaseIds.All(SnapshotWire.ValidId)
            || extended.DatabaseIds.Distinct(StringComparer.Ordinal).Count() != extended.DatabaseIds.Length)
        {
            throw new InvalidDataException();
        }
        return source with { Scope = extended.Scope, DatabaseIds = extended.DatabaseIds };
#endif
    }

#if !CUSTOS_LEGACY
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 3,
    };

    private record Reply(int Protocol, string GrantId, string Root, string Mount, string FileSystem,
        string PolicySha256, int TimeoutSeconds, long Extents);

    private sealed record ExtendedReply(int Protocol, string GrantId, string Root, string Mount, string FileSystem,
        string PolicySha256, int TimeoutSeconds, long Extents, SnapshotScope Scope, string[] DatabaseIds)
        : Reply(Protocol, GrantId, Root, Mount, FileSystem, PolicySha256, TimeoutSeconds, Extents);
#endif

    private static bool IsPath(string? value) => value is { Length: > 0 and < 4096 } && value[0] == '/'
        && StrictUtf8.GetByteCount(value) < 4096 && !value.Any(char.IsControl)
        && !value.Contains('\uFFFD', StringComparison.Ordinal)
        && (value == "/" || value[1..].Split('/').All(p => p is not ("" or "." or "..")));

    private static bool HexHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool ValidRelease(string? value) => value is { Length: >= 5 and <= 16 }
        && Version.TryParse(value, out var version) && version.Major == 2 && version.Minor <= 99999
        && version.Build is >= 0 and <= 99999 && version.Revision == -1 && version.ToString(3) == value;

    private static string PublicKeyBlob(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        string[] fields = line.Split(' ', 3);
        Span<byte> data = stackalloc byte[51];
        if (fields.Length < 2 || fields[0] != "ssh-ed25519" || line.Any(char.IsControl)
            || fields[1].Length != 68 || !Convert.TryFromBase64String(fields[1], data, out int size) || size != data.Length
            || !data.StartsWith("\0\0\0\u000Bssh-ed25519\0\0\0\u0020"u8))
        {
            throw new ArgumentException("An SSH Ed25519 public key is required.", nameof(line));
        }
        return Convert.ToBase64String(data);
    }
}
