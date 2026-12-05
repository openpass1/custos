using System.Collections.Concurrent;
using System.Globalization;
using Custos.Core.Model;

namespace Custos.Core.Destinations;

public sealed partial class LocalStore
{
    internal FilePathLimits? KnownPathLimits { get; set; }
    internal string? CredentialId { get; init; }
    internal string? NetworkLocation { get; init; }
    internal string? ExpectedVolumeRoot { get; init; }

    private sealed record ProfileKey(string Root, string? Volume, string? Account, string? Credential, long CredentialRevision, WormSettings? Protection);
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
        if (CustosEdition.IsLegacy)
        {
            return new(new(), [], false, true);
        }
        return _session.Run(() => ReadPathLimits(probe, refresh, cancellationToken));
    }

    /// <summary>A disconnected NAS or removable disk must not redirect either a probe or a backup onto a local disk.</summary>
    public override void CheckReady()
    {
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && !string.IsNullOrEmpty(Root))
        {
            _session.Run(() => ReadUnixVolume(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root))));
        }
    }

    private UnixFileVolume.Volume ReadUnixVolume(string root)
    {
        var volume = UnixFileVolume.Read(root, _platform as IUnixDestinationMounts);
        UnixMountGuard.Check(root, volume.CanonicalPath, volume.Mount, Kind, ExpectedVolumeRoot);
        return volume;
    }

    private DestinationPathProfile ReadPathLimits(bool probe, bool refresh, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));
        FilePathLimits declared;
        bool network;
        bool measureNames;
        string? identity;
        Action<string>? makeTrialFolder = null;
        if (OperatingSystem.IsWindows())
        {
            var volume = WindowsFileVolume.Read(root);
            network = volume.Network || Kind == DestinationKinds.Unc;
            declared = new FilePathLimits(MaxComponentUtf16: volume.ComponentLimit, MaxPathUtf16: 32767)
            {
                CaseSensitive = false, NormalizationSensitive = true, UsesWindowsNames = true,
            };
            identity = volume.Serial is { } serial ? volume.Root + "|" + serial.ToString(CultureInfo.InvariantCulture)
                : Kind == DestinationKinds.Usb ? null : volume.Root;
            measureNames = network;
            if (Worm is null)
            {
                makeTrialFolder = WindowsFileVolume.CreateExclusiveDirectory;
            }
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var volume = ReadUnixVolume(root);
            network = volume.Mount.Network;
            declared = volume.Limits;
            identity = volume.Mount.Identity is { } id ? volume.Mount.FileSystem + "|" + id : null;
            measureNames = volume.MeasureNames;
            if (Worm is null)
            {
                makeTrialFolder = UnixFileVolume.CreateExclusiveDirectory;
            }
        }
        else
        {
            return new(new(), [], false, true);
        }

        long revision = CredentialId is { } credential ? CredentialRevisions.GetValueOrDefault(credential) : 0;
        var key = new ProfileKey(NetworkLocation ?? root, identity, Account, CredentialId, revision, Worm);
        var gate = ProfileLocks[(uint)key.GetHashCode() % (uint)ProfileLocks.Length];
        // An unidentified volume must never inherit another disk's limits at the same mount or drive letter.
        bool cacheable = identity is not null;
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
            if (declared.MaxComponentUtf16 is int units)
            {
                details.Add(Messages.Format(Messages.PathLimitVolumeName, units));
            }
            if (declared.MaxComponentUtf8 is int bytes)
            {
                details.Add(Messages.Format(Messages.PathLimitVolumeNameBytes, bytes));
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
                if (network || measureNames)
                {
                    details.Add(Messages.PathProbeUnknown);
                }
                return new(declared, [.. details], false, network || measureNames);
            }

            Directory.CreateDirectory(root);
            FilePathProbe.CheckWrite(root, cancellationToken);
            details.Add(Messages.PathProbeWriteOk);
            var profile = measureNames ? FilePathProbe.Measure(root, declared, makeTrialFolder, details, cancellationToken, network)
                : new DestinationPathProfile(declared, [.. details], true, false);
            if (!OperatingSystem.IsWindows() && Worm is null && profile.CleanupWarning is null
                && (declared.CaseSensitive is null || declared.NormalizationSensitive is null))
            {
                profile = FilePathProbe.MeasureComparison(root, profile, cancellationToken);
            }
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
