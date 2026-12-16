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
}

/// <summary>Trusted installation block embedded in the executor, never received from an SSH peer.</summary>
public static class SnapshotSetup
{
    public const string InfoCommand = "snapshot-info-v2";
    public const int InfoLimit = 16384;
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
        string release, bool offline, int reserveMiB = 1024, int timeoutSeconds = 1800)
    {
        if (CustosEdition.IsLegacy)
        {
            throw new PlatformNotSupportedException();
        }
        _ = LoginName(grantId);
        if (!IsPath(root) || root == "/" || !HexHash(signingKeySha256)
            || !ValidRelease(release) || reserveMiB is < 16 or > 1048576 || timeoutSeconds is < 10 or > 3600)
        {
            throw new ArgumentException("Invalid snapshot installation settings.");
        }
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
        string settings = string.Join(' ', grantId, blob, Convert.ToBase64String(StrictUtf8.GetBytes(root)),
            signingKeySha256.ToLowerInvariant(), release, offline ? "offline" : "github",
            reserveMiB.ToString(CultureInfo.InvariantCulture), timeoutSeconds.ToString(CultureInfo.InvariantCulture));
        return "/usr/bin/sudo /usr/bin/env -i PATH=/usr/sbin:/usr/bin:/sbin:/bin LC_ALL=C /usr/bin/python3 -I -S - "
            + settings + " <<'" + end + "'\n" + installer + "\n" + end + "\n";
    }

    public static SnapshotSourceInfo ParseInfo(ReadOnlySpan<byte> data, string grantId, string root)
    {
#if CUSTOS_LEGACY
        throw new PlatformNotSupportedException();
#else
        _ = LoginName(grantId);
        if (data.Length is 0 or > InfoLimit)
        {
            throw new InvalidDataException();
        }
        Reply? info;
        try
        {
            info = JsonSerializer.Deserialize<Reply>(data, Options);
        }
        catch (JsonException)
        {
            throw new InvalidDataException();
        }
        if (info is not { Protocol: 2, TimeoutSeconds: >= 10 and <= 3600 } || info.GrantId != grantId
            || !IsPath(root) || info.Root != root || !IsPath(info.Mount) || info.Mount == root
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
        return new(root, info.Mount, info.FileSystem, info.PolicySha256, info.TimeoutSeconds, info.Extents);
#endif
    }

#if !CUSTOS_LEGACY
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 2,
    };

    private sealed record Reply(int Protocol, string GrantId, string Root, string Mount, string FileSystem,
        string PolicySha256, int TimeoutSeconds, long Extents);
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
