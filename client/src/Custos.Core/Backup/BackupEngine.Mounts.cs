using System.Globalization;
using System.Text.Json;
using Custos.Core.Destinations;
using Custos.Core.Json;

namespace Custos.Core.Backup;

/// <summary>A volume supplying a source or a subtree. Session identifies this particular mount only during a run.</summary>
public sealed record SourceMount(string Point, string Identity, string Session = "");

/// <summary>Platforms that can enumerate the mount points visible below a source.</summary>
public interface ISourceMounts
{
    IReadOnlyList<SourceMount> ReadSourceMounts(string source);
}

public sealed partial class BackupEngine
{
    // An unmounted filesystem can leave a perfectly readable directory. Check before scanning, before
    // publishing a set or deleting from a mirror, and after verification before rotating old chains.
    // The persistent baseline changes atomically with the file stamps, never on a failed or partial run.
    private void CheckSourceMounts(RunContext run)
    {
        if (IsRemote(run.Task) || run.Task.Sources.Count == 0)
        {
            return;
        }

        Dictionary<string, List<SourceMount>>? baseline = run.SourceMounts;
        bool first = baseline is null;
        // An explicitly reapproved full application task may use a replacement disk. Its baseline
        // comes from the just-validated plan, including session IDs for this particular run.
        if (first && run.Task.Application is null && run.State.SourceMounts is { } saved)
        {
            try
            {
                baseline = JsonSerializer.Deserialize(saved, ConfigJsonContext.Default.SourceMountMap)
                    ?? throw new BackupException(Messages.SourceMountStateInvalid);
            }
            catch (JsonException ex)
            {
                throw new BackupException(Messages.SourceMountStateInvalid, ex);
            }
        }

        var current = new Dictionary<string, List<SourceMount>>(StringComparer.Ordinal);
        foreach (var source in run.Task.Sources)
        {
            if (IsNetworkPath(source.Path) || !Path.IsPathFullyQualified(source.Path))
            {
                continue;
            }

            var path = NormalizeLocalPath(source.Path);
            string key = source.Id + "|" + path;
            var mounts = ReadMounts(path);
            if (run.Task.Application is not null)
            {
                RequireApplicationMounts(run, path, mounts);
            }
            if (baseline is not null && baseline.TryGetValue(key, out var previous))
            {
                foreach (var old in previous)
                {
                    if (!mounts.Any(m => m.Point == old.Point && m.Identity == old.Identity && (first || m.Session == old.Session)))
                    {
                        throw new BackupException(Messages.Format(Messages.SourceMountChanged, path, old.Point));
                    }
                }
                if (!first && previous.Count != mounts.Count)
                {
                    throw new BackupException(Messages.Format(Messages.SourceMountChanged, path, path));
                }
            }
            current[key] = mounts;
        }
        run.SourceMounts = current;
    }

    private static void RequireApplicationMounts(RunContext run, string path, List<SourceMount> current)
    {
        if (run.Request.ApplicationMounts is not { } expected || !expected.TryGetValue(path, out var mounts)
            || mounts.Count == 0 || !current.SequenceEqual(mounts))
        {
            throw new BackupException(Messages.Format(Messages.SourceMountChanged, path, path));
        }
    }

    private List<SourceMount> ReadMounts(string path)
    {
        if (_platform is ISourceMounts mounts)
        {
            return [.. mounts.ReadSourceMounts(path)];
        }

        if (OperatingSystem.IsWindows())
        {
            var volume = WindowsFileVolume.Read(path);
            return [new SourceMount(volume.Root, volume.Serial?.ToString(CultureInfo.InvariantCulture) ?? "")];
        }

        if (OperatingSystem.IsMacOS())
        {
            var volume = UnixFileVolume.Read(path);
            UnixMountGuard.Check(path, volume.CanonicalPath, volume.Mount, Model.DestinationKinds.Local, null);
            // The Darwin fsid can change on remount. Only compare it within the same run.
            return [new SourceMount(volume.Mount.Point, volume.Mount.FileSystem, volume.Mount.Identity ?? "")];
        }
        return [];
    }
}
