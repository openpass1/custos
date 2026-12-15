using System.Security.Cryptography;
using System.Text;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Service.Platform;
using Custos.Linux.Profiles;

namespace Custos.Linux.Analysis;

// A discovery provider supplies the physical roots and the checks to repeat on the mounted view.
// The capture and delivery layers do not know how a product names its databases or stores mail.
internal sealed record StrictCapturePlan(VolumePart Source, string OriginUuid, string[] Roots, string[] Components,
    Action<string, CancellationToken> ConfirmLayout);

internal static class StrictApplicationPlanner
{
    // An isolated host need not enrol in Monitor just to specify a backup directory. Use a
    // stable, machine-private destination ID for preview and confirmation. Never save a second task.
    internal static TaskDefinition LocalTemplate(string path)
    {
        string digest = KeyFileProtector.SignPlan(Encoding.UTF8.GetBytes("custos/strict/destination/1\0" + path));
        string id = Guid.ParseExact(digest[..32], "N").ToString("D");
        return new TaskDefinition { Id = "", Revision = 0, Destinations = [new() { Id = id, Path = path }] };
    }

    internal static bool CanStart(TaskDefinition task, QueuedRun run)
    {
        if (task.Application is not { } app)
        {
            return run.StrictApproval is null;
        }
        return ProfileCatalog.Resolve(app.Kind) switch
        {
            { } profile when ApplicationPolicy.RequiresManualApproval(app) =>
                (profile.IsStrict ? ApplicationPolicy.IsStrict(app) : ApplicationPolicy.IsLogical(app))
                && run.Trigger == RunTriggers.Manual && run.StrictApproval == (task.Revision, app.PlanId)
                && task.Schedule.Type == ScheduleTypes.Manual && !task.Schedule.CatchUp && task.Enabled,
            { IsStrict: false } => ApplicationPolicy.IsLogical(app) && run.StrictApproval is null
                && (run.Trigger != RunTriggers.Remote || ApplicationPolicy.CanRemote(app)),
            _ => false,
        };
    }

    internal static PreparedApplication Build(ApplicationProfile profile, TaskDefinition template, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Native.IsRoot || !Lvm.Installed || Tool.Find("tar") is null || Tool.Find("gzip") is null
            || Tool.Find("blkid") is null || Tool.Find("mount") is null || Tool.Find("umount") is null)
        {
            throw new ApplicationPlanException("storage", LinuxStrings.AppStrictToolsError);
        }

        var (strict, fingerprint) = ProfileDiscovery.Strict(profile, token);
        try
        {
            return Prepare(template, strict, fingerprint, MountTable.Read(), PrivateDirectory, FileSystemId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            token.ThrowIfCancellationRequested();
            throw new ApplicationPlanException("storage", LinuxStrings.AppStrictStorageError);
        }
    }

    internal static PreparedApplication Prepare(TaskDefinition template, StrictCapturePlan strict, string fingerprint,
        MountTable mounts, Func<string, bool> trusted, Func<MountEntry, Guid> fileSystemId)
    {
        var source = strict.Source;
        if (!source.CanSnapshot || source.Volume is null || source.Mount != mounts.At("/") || source.Extents <= 0
            || strict.Roots.Length == 0 || strict.Roots.Any(p => !AnalysisRequest.ValidRoot(p)
                || mounts.Of(p) != source.Mount || mounts.Below(p).Any()))
        {
            throw new ApplicationPlanException("storage", LinuxStrings.AppStrictStorageError);
        }

        var task = new TaskDefinition
        {
            Id = template.Id, Name = template.Name, Enabled = true,
            Schedule = new() { Type = ScheduleTypes.Manual, CatchUp = false },
            BackupType = BackupTypes.Full,
            Layout = new() { SeparateFolders = true, KeepTopDir = true },
            Filters = new() { Exclude = [], SkipSystem = false, SkipTemp = false },
            Archive = new() { Format = ArchiveFormats.None },
            Verify = new() { EveryRuns = 1 },
            Vss = new() { Enabled = true, OnFailure = VssFailureActions.Abort },
            Retention = new() { Mode = RetentionModes.None },
            Sources = [.. strict.Roots.Select(path => new TaskSource { Path = path, Kind = File.Exists(path) ? SourceKinds.File : SourceKinds.Folder })],
        };

        // A destination on the origin would itself consume the COW reserve while writing the archive.
        var sessions = new Dictionary<string, IReadOnlyList<SourceMount>>(StringComparer.Ordinal);
        var ids = new HashSet<Guid>();
        using var buffer = new MemoryStream();
        using var facts = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        facts.Write("custos/strict/1");
        facts.Write(fingerprint);
        facts.Write(strict.OriginUuid);
        var targets = ApplicationTargets.FromLocal(template.Destinations) ?? throw DestinationError();
        foreach (var dest in targets.Copy())
        {
            string path = Path.TrimEndingDirectorySeparator(dest.Path);
            if (dest.Kind != DestinationKinds.Local || dest.ProtectsFiles || dest.CredentialId is not null
                || !Guid.TryParseExact(dest.Id, "D", out var id) || id == Guid.Empty || !ids.Add(id)
                || !AnalysisRequest.ValidRoot(path) || PathVariables.HasVariables(path)
                || mounts.Of(path) is not { MountId: > 0, Root: "/", FileSystem: "ext4" or "xfs" } mount
                || mount.Major == source.Mount.Major && mount.Minor == source.Mount.Minor
                || mounts.Below(path).Any() || mounts.Entries.Count(m => m.Major == mount.Major && m.Minor == mount.Minor) != 1
                || sessions.Keys.Any(other => Overlap(path, other)) || strict.Roots.Any(p => Overlap(p, path))
                || Overlap(path, CustosInfo.DataDirectory) || Overlap(path, CustosInfo.LogsDirectory) || !trusted(path))
            {
                throw DestinationError();
            }

            var volumeId = fileSystemId(mount);
            if (volumeId == Guid.Empty)
            {
                throw DestinationError();
            }
            facts.Write(volumeId.ToByteArray());
            var stamp = SourceMounts.Describe(mount);
            sessions.Add(path, [stamp]);
            task.Destinations.Add(dest);
            facts.Write(path);
            facts.Write(stamp.Point);
            facts.Write(stamp.Identity);
        }
        string digest = Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
        string volume = LinuxStrings.Format(LinuxStrings.CliCarbonioPlan, source.Name, source.Mount.FileSystem,
            Sizes.Format(source.Volume.GroupFree), Sizes.Format(checked(source.Extents * source.Volume.ExtentSize)));
        return new(task, digest, new Dictionary<string, string>(StringComparer.Ordinal),
            [volume, .. strict.Components], new Dictionary<string, string>(StringComparer.Ordinal), sessions, targets, strict);
    }

    // A replacement drive can reuse /dev/sdb1 and the same mount point between boots.
    internal static Guid FileSystemId(MountEntry mount)
    {
        if (!mount.Source.StartsWith("/dev/", StringComparison.Ordinal))
        {
            return Guid.Empty;
        }
        string device = Native.ResolvePath(mount.Source);
        if (!device.StartsWith("/dev/", StringComparison.Ordinal)
            || !Native.IsBlockDevice(device, (int)mount.Major, (int)mount.Minor))
        {
            return Guid.Empty;
        }
        var (code, _) = Tool.Run("blkid", ["-p", "-s", "UUID", "-o", "value", "--", device],
            out string value, TimeSpan.FromSeconds(15));
        return code == 0 && Guid.TryParseExact(value.Trim(), "D", out var uuid) ? uuid : Guid.Empty;
    }

    private static ApplicationPlanException DestinationError() => new("storage", LinuxStrings.AppStrictDestinationError);
    private static bool Overlap(string a, string b) => SnapshotPlan.Inside(a, b) || SnapshotPlan.Inside(b, a);

    // Check every component, without following links. Reject paths an unprivileged user can move.
    internal static bool PrivateDirectory(string path)
    {
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
        {
            if (Native.Stat(part) is not { Uid: 0 } stat || (stat.Mode & 0xf000) != 0x4000
                || (stat.Mode & 0x12) != 0 || part == path && (stat.Mode & 0x1ff) != 0x1c0)
            {
                return false;
            }
        }
        return true;
    }
}
