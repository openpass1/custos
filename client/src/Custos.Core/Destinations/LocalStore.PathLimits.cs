using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Custos.Core.Model;

namespace Custos.Core.Destinations;

public sealed partial class LocalStore
{
    internal FilePathLimits? KnownPathLimits { get; set; }
    internal string? CredentialId { get; init; }

    private sealed record ProfileKey(string Root, string Volume, uint? Serial, string? Account, string? Credential, long CredentialRevision, WormSettings? Protection);
    private sealed record CachedProfile(DateTimeOffset Until, DestinationPathProfile Profile, string? Error = null);
    private static readonly ConcurrentDictionary<ProfileKey, CachedProfile> PathProfiles = new();
    private static readonly SemaphoreSlim[] ProfileLocks = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();

    private static readonly ConcurrentDictionary<string, long> CredentialRevisions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A changed password or account invalidates even a probe still running with the old logon.</summary>
    public static void ForgetPathProfiles(string credentialId)
    {
        ArgumentNullException.ThrowIfNull(credentialId);
        CredentialRevisions.AddOrUpdate(credentialId, 1, static (_, previous) => previous + 1);
        foreach (var key in PathProfiles.Keys)
        {
            if (string.Equals(key.Credential, credentialId, StringComparison.OrdinalIgnoreCase))
            {
                PathProfiles.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Queries the destination under its network logon. Only an explicitly permitted probe may create files.</summary>
    public DestinationPathProfile GetPathLimits(bool probe = false, bool refresh = false, CancellationToken cancellationToken = default)
    {
        if (KnownPathLimits is { } known)
        {
            return new(known, [], true, false);
        }
        if (!OperatingSystem.IsWindows() || CustosEdition.IsLegacy)
        {
            return new(new(), [], false, true);
        }
        return WindowsSessionLimits(probe, refresh, cancellationToken);
    }

    [SupportedOSPlatform("windows")]
    private DestinationPathProfile WindowsSessionLimits(bool probe, bool refresh, CancellationToken cancellationToken) =>
        _session.Run(() => WindowsPathLimits(probe, refresh, cancellationToken));

    [SupportedOSPlatform("windows")]
    private DestinationPathProfile WindowsPathLimits(bool probe, bool refresh, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));
        var volume = WindowsFileVolume.Read(root);
        bool network = volume.Network || Kind == DestinationKinds.Unc;
        var declared = new FilePathLimits(MaxComponentUtf16: volume.ComponentLimit, MaxPathUtf16: 32767);
        long revision = CredentialId is { } id ? CredentialRevisions.GetValueOrDefault(id) : 0;
        var key = new ProfileKey(root, volume.Root, volume.Serial, Account, CredentialId, revision, Worm);
        var gate = ProfileLocks[(uint)key.GetHashCode() % (uint)ProfileLocks.Length];
        // Never reuse a result on an unidentified USB disk. The same drive letter may be another disk.
        bool cacheable = Kind != DestinationKinds.Usb || volume.Serial.HasValue;
        gate.Wait(cancellationToken);
        try
        {
            if (refresh)
            {
                PathProfiles.TryRemove(key, out _);
            }
            else if (cacheable && PathProfiles.TryGetValue(key, out var saved) && saved.Until > DateTimeOffset.UtcNow)
            {
                if (probe && saved.Error is { } error)
                {
                    throw new StoreException(error);
                }
                return saved.Profile;
            }

            var details = new List<string>();
            if (volume.ComponentLimit is int units)
            {
                details.Add(Messages.Format(Messages.PathLimitVolumeName, units));
            }
            if (Worm is { LockHours: <= 0 })
            {
                // The user-specified "within the first hour" cannot guarantee even a few seconds. Opening
                // the directory for listing verifies the account without leaving an immutable test object.
                if (probe)
                {
                    using var listing = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
                    _ = listing.MoveNext();
                    details.Add(Messages.PathProbeWormReadOnly);
                }
                else
                {
                    details.Add(Messages.PathProbeUnknown);
                }
                return new(declared, [.. details], false, true);
            }
            if (!probe)
            {
                if (network || volume.ComponentLimit is null)
                {
                    details.Add(Messages.PathProbeUnknown);
                }
                return new(declared, [.. details], false, network || volume.ComponentLimit is null);
            }

            Directory.CreateDirectory(root);
            WindowsPathProbe.CheckWrite(root, cancellationToken);
            details.Add(Messages.PathProbeWriteOk);
            var result = network ? WindowsPathProbe.Measure(root, declared, Worm is null, details, cancellationToken) : declared;
            bool incomplete = result.MaxComponentUtf16 is null && result.MaxComponentUtf8 is null
                || network && result.MaxPathUtf8 is null && result.MaxPathUtf16 == declared.MaxPathUtf16;
            var profile = new DestinationPathProfile(result, [.. details], true, incomplete);
            if (cacheable)
            {
                if (PathProfiles.Count >= 512)
                {
                    // A long-running agent may see many changing task variables or removable drives.
                    PathProfiles.Clear();
                }
                PathProfiles[key] = new(DateTimeOffset.UtcNow.AddHours(6), profile);
            }
            return profile;
        }
        catch (Exception ex) when (probe && cacheable && (ex is IOException or UnauthorizedAccessException))
        {
            // A task set can share one NAS. A failed trial (especially a WORM cleanup) must not create
            // another trial per task. An explicit test always invalidates this result first.
            if (!PathProfiles.TryGetValue(key, out var saved) || saved.Until <= DateTimeOffset.UtcNow)
            {
                if (PathProfiles.Count >= 512)
                {
                    PathProfiles.Clear();
                }
                var fallback = new DestinationPathProfile(declared, [ex.Message], false, true);
                PathProfiles[key] = new(DateTimeOffset.UtcNow.AddMinutes(30), fallback, ex.Message);
            }
            throw;
        }
        finally
        {
            gate.Release();
        }
    }
}
