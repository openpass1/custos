using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Custos.Core;
using Custos.Core.Backup;

namespace Custos.Service.Platform;

/// <summary>
/// Shadow copies (VSS) of the source volumes, made through WMI (<c>Win32_ShadowCopy</c>, context "ClientAccessible":
/// no writers, the provider of Windows). A shadow copy is read through its device path
/// (<c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\…</c>) and deleted when the run ends.
/// </summary>
/// <remarks>
/// Such a shadow copy outlives the process, so the ids of the ones made are written to a file and any left there by a
/// crash are deleted when the service starts again.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class ShadowCopies(string pendingFile)
{
    private readonly Lock _fileLock = new();

    public ISnapshotSet Create(IReadOnlyCollection<string> paths)
    {
        var volumes = paths.Select(VolumeRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var made = new List<Shadow>();
        try
        {
            foreach (string volume in volumes)
            {
                made.Add(CreateOne(volume));
            }
        }
        catch (Exception ex)
        {
            foreach (var shadow in made)
            {
                Delete(shadow.Id);
            }

            // The engine applies the configured VSS failure policy to BackupException.
            if (IsSnapshotError(ex))
            {
                throw new BackupException(DescribeError(ex), ex);
            }

            throw;
        }

        return new Set(this, made);
    }

    /// <summary>Deletes the shadow copies a crashed run left behind.</summary>
    public int DeleteLeftovers()
    {
        List<string> ids;
        lock (_fileLock)
        {
            if (!File.Exists(pendingFile))
            {
                return 0;
            }

            ids = [.. File.ReadAllLines(pendingFile).Select(l => l.Trim()).Where(l => l.Length > 0)];
        }

        int deleted = 0;
        foreach (string id in ids)
        {
            if (Guid.TryParse(id, out var shadowId) && Delete(shadowId))
            {
                deleted++;
            }
        }

        return deleted;
    }

    private Shadow CreateOne(string volume)
    {
        using var wmi = new ShadowCopyWmi();
        var (code, rawId) = wmi.Create(VolumeName(volume));
        if (code != 0)
        {
            throw new BackupException($"{volume}: {DescribeCode(code)}");
        }
        if (!Guid.TryParse(rawId, out var id) || id == Guid.Empty)
        {
            throw new BackupException(Messages.Format(Messages.SnapshotLost, volume));
        }

        try
        {
            Remember(id, add: true);
            string device = Device(wmi, id) ?? throw new BackupException(Messages.Format(Messages.SnapshotLost, volume));
            return new Shadow(volume, id, device);
        }
        catch
        {
            // The caller has not yet added this shadow to the set it releases on failure.
            Delete(id);
            throw;
        }
    }

    private static string? Device(ShadowCopyWmi wmi, Guid id)
    {
        string? device = wmi.Device(id);
        return device != null && device.StartsWith(@"\\?\GLOBALROOT\Device\", StringComparison.OrdinalIgnoreCase)
            ? device.TrimEnd('\\') : null;
    }

    private static bool IsSnapshotError(Exception ex) =>
        ex is COMException or UnauthorizedAccessException or IOException or InvalidCastException or TypeInitializationException or PlatformNotSupportedException;

    private static string DescribeError(Exception ex)
    {
        var cause = ex.GetBaseException();
        return $"0x{cause.HResult:X8} {cause.Message}";
    }

    private bool Delete(Guid id)
    {
        try
        {
            using var wmi = new ShadowCopyWmi();
            bool deleted = wmi.Delete(id);
            // A snapshot that already disappeared also needs no further cleanup.
            Remember(id, add: false);
            return deleted;
        }
        catch (Exception ex) when (IsSnapshotError(ex))
        {
            // Stays in the file; the next start tries again.
            return false;
        }
    }

    private void Remember(Guid id, bool add)
    {
        lock (_fileLock)
        {
            var ids = File.Exists(pendingFile) ? File.ReadAllLines(pendingFile).Select(l => l.Trim()).Where(l => l.Length > 0).ToList() : [];
            ids.RemoveAll(i => Guid.TryParse(i, out var saved) && saved == id);
            if (add)
            {
                ids.Add(id.ToString("B"));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(pendingFile)!);
            File.WriteAllLines(pendingFile, ids);
        }
    }

    /// <summary>The root of the volume a path is on: <c>C:\</c>, or a mount point folder.</summary>
    private static string VolumeRoot(string path)
    {
        var buffer = new char[1024];
        if (!NativeMethods.GetVolumePathName(Path.GetFullPath(path), buffer, buffer.Length))
        {
            throw new BackupException($"{path}: {new Win32Exception().Message}");
        }

        string root = new string(buffer).TrimEnd('\0');
        return root.EndsWith('\\') ? root : root + "\\";
    }

    /// <summary>The volume GUID path (<c>\\?\Volume{…}\</c>) of a volume root, which WMI takes for any volume.</summary>
    private static string VolumeName(string volumeRoot)
    {
        var buffer = new char[64];
        return NativeMethods.GetVolumeNameForVolumeMountPoint(volumeRoot, buffer, buffer.Length)
            ? new string(buffer).TrimEnd('\0')
            : volumeRoot;
    }

    private static string DescribeCode(uint code) => code switch
    {
        1 => "access denied (1)",
        2 => "invalid argument (2)",
        3 => "the volume was not found (3)",
        4 => "the volume does not support shadow copies (4)",
        5 => "this shadow copy context is not supported (5)",
        6 => "not enough storage for the shadow copy (6)",
        7 => "the volume is in use (7)",
        8 => "the maximum number of shadow copies is reached (8)",
        9 => "another shadow copy operation is in progress (9)",
        10 => "the shadow copy provider refused (10)",
        11 => "the shadow copy provider is not registered (11)",
        12 => "the shadow copy provider failed (12)",
        _ => $"unknown error ({code})",
    };

    private sealed record Shadow(string VolumeRoot, Guid Id, string Device);

    private sealed class Set(ShadowCopies owner, List<Shadow> shadows) : ISnapshotSet
    {
        private bool _disposed;

        public string Map(string path)
        {
            string full = Path.GetFullPath(path);
            foreach (var shadow in shadows.OrderByDescending(s => s.VolumeRoot.Length))
            {
                if (full.StartsWith(shadow.VolumeRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return shadow.Device + "\\" + full[shadow.VolumeRoot.Length..];
                }

                // "D:\" given as "D:" or the volume root itself.
                if (string.Equals(full + "\\", shadow.VolumeRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return shadow.Device + "\\";
                }
            }

            // The engine detects the unchanged local path before the scan and applies the task's
            // abort/continue policy. Network paths are always read via their session.
            return path;
        }

        public string? Verify()
        {
            foreach (var shadow in shadows)
            {
                try
                {
                    using var wmi = new ShadowCopyWmi();
                    if (!string.Equals(Device(wmi, shadow.Id), shadow.Device, StringComparison.OrdinalIgnoreCase))
                    {
                        return Messages.Format(Messages.SnapshotLost, shadow.VolumeRoot);
                    }
                }
                catch (Exception ex) when (IsSnapshotError(ex))
                {
                    return Messages.Format(Messages.SnapshotLost, shadow.VolumeRoot) + " " + DescribeError(ex);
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
            foreach (var shadow in shadows)
            {
                owner.Delete(shadow.Id);
            }
        }
    }
}
