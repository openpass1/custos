using System.Security.Cryptography;
using System.Text;
using Custos.Core;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Service.Platform;
using Custos.Linux.Profiles;

namespace Custos.Linux.Analysis;

internal sealed record PreparedApplication(TaskDefinition Task, string Fingerprint,
    IReadOnlyDictionary<string, string> Links, string[] Notices, IReadOnlyDictionary<string, string> Paths,
    IReadOnlyDictionary<string, IReadOnlyList<SourceMount>> Mounts, ApplicationTargets Targets, StrictCapturePlan? Strict = null)
{
    internal Action<CancellationToken>? Guard { get; init; }
}

internal sealed class ApplicationPlanException(string reason, string? detail = null) : Exception(detail ?? reason)
{
    public string Reason { get; } = reason;
    public string? Detail { get; } = detail;
}

/// <summary>Turn one explicit, bounded analysis into a standalone, reproducible pilot task.
/// Application configuration can identify a saved source. It never supplies login details or tools.</summary>
internal static class ApplicationPlanner
{
    internal static PreparedApplication Build(string kind, string root, TaskDefinition template,
        IBackupPlatform platform, Func<string, Credential?> credential, CancellationToken token) =>
        Build(ProfileCatalog.Resolve(kind) ?? throw new ApplicationPlanException("unavailable"), root, template, platform, credential, token);

    internal static PreparedApplication Build(ApplicationProfile profile, string root, TaskDefinition template,
        IBackupPlatform platform, Func<string, Credential?> credential, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!StaticPath(root) || profile.Capture != ProfileStep.LogicalCapture)
        {
            throw new ApplicationPlanException("unavailable");
        }

        root = Path.TrimEndingDirectorySeparator(root);
        try
        {
            var before = Prepare(profile, root, template, credential, token);
            before.Inventory.Nextcloud?.CheckStock(token);
            var info = Inspect(before, platform, token);
            // A probe can take several seconds. Reject changed facts, including link targets,
            // selected tools and mounts, before returning the task for approval or execution.
            var after = Prepare(profile, root, template, credential, token);
            if (before.Prepared.Fingerprint != after.Prepared.Fingerprint || before.Inventory.Nextcloud != after.Inventory.Nextcloud
                || before.Inventory.LocalStorage != after.Inventory.LocalStorage
                || !before.Prepared.Targets.Matches(after.Prepared.Task.Destinations))
            {
                throw new ApplicationPlanException("plan_changed");
            }

            var server = after.Prepared.Task.DbServers[0];
            string name = server.Include[0];
            after.Inventory.Observe(after.Number, template.DbServers[after.Number - 1], info);
            var comparer = DbTools.NameComparer(server.Engine, info.CaseSensitiveNames);
            if (after.Inventory.SinglePlan?.Binding is not { Visibility: "visible", Selection: "selected" }
                || DbTools.SystemDatabases(server.Engine).Contains(name, comparer)
                || info.Databases.Where(n => comparer.Equals(n, name)).Take(2).ToArray() is not [var actual] || actual != name)
            {
                throw new ApplicationPlanException("database");
            }
            if (info.DataDir is { } folder && AnalysisRequest.ValidPath(folder) && DbFinder.IsThisComputer(server.Host)
                && after.Prepared.Task.Sources.Select(s => s.Path).Concat(after.Prepared.Task.Destinations.Select(d => d.Path))
                    .Any(p => Overlap(p, Path.TrimEndingDirectorySeparator(folder))))
            {
                throw new ApplicationPlanException("storage");
            }

            token.ThrowIfCancellationRequested();
            byte[] digest = Hash(after.Prepared.Fingerprint + (info.CaseSensitiveNames ? "1" : "0") + info.DataDir);
            return after.Prepared with
            {
                Fingerprint = Convert.ToHexString(digest),
                Guard = after.Inventory.LocalStorage is { } local ? local.Confirm
                    : after.Inventory.Nextcloud?.Guard(platform, after.Prepared.Task.Clone().DbServers[0]),
            };
        }
        catch (Exception ex) when (ex is ConfigException or BackupException or DbException)
        {
            token.ThrowIfCancellationRequested();
            throw new ApplicationPlanException("database");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            throw new ApplicationPlanException("unavailable");
        }
    }

    private sealed record Draft(PreparedApplication Prepared, ApplicationInventory Inventory, int Number, string? User);

    private static Draft Prepare(ApplicationProfile profile, string root, TaskDefinition template, Func<string, Credential?> credential,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var targets = ApplicationTargets.FromLocal(template.Destinations) ?? throw new ApplicationPlanException("storage");
        var inventory = ApplicationInventory.ReadProfile(profile, root, template.DbServers, token);
        if (inventory.SinglePlan?.Issues is [LocalStorageRules.Unknown or LocalStorageRules.Outside or LocalStorageRules.Override])
        {
            throw new ApplicationPlanException("storage", inventory.SinglePlan.Issues[0] switch
            {
                LocalStorageRules.Unknown => LinuxStrings.AppStorageUnconfirmed,
                LocalStorageRules.Outside => LinuxStrings.AppStorageOutside,
                _ => LinuxStrings.AppStorageOverride,
            });
        }
        if (inventory.SinglePlan is not { } plan || plan.Issues.Any(i => i is not ("wp_uploads_default" or "mail_template")))
        {
            throw new ApplicationPlanException("unavailable");
        }
        if (plan.Database is not { } database || plan.Binding is not { Endpoint: "configured", Source: int number }
            || plan.Binding.Selection == "excluded" || database.Name.StartsWith('-') || database.Name is "." or "..")
        {
            throw new ApplicationPlanException("database");
        }
        var saved = template.DbServers[number - 1];
        var cloud = inventory.Nextcloud;
        // A publisher may name application config fields but must not choose a database
        // through a wildcard in the administrator's template.
        if (profile.Pin.Publisher is not null && (saved.AllDatabases || saved.Include is not [var allowed]
            || allowed != database.Name || saved.Exclude.Count != 0))
        {
            throw new ApplicationPlanException("database", LinuxStrings.AppExternalDatabase);
        }
        if (profile.Discovery == ProfileStep.NextcloudConfig && (cloud is null || saved.AllDatabases
            || saved.Include is not [var selected] || selected != database.Name || saved.Exclude.Count != 0
            || string.IsNullOrEmpty(saved.CredentialId)))
        {
            throw new ApplicationPlanException("database", LinuxStrings.AppNcSource);
        }
        var task = new TaskDefinition
        {
            Id = template.Id,
            Name = template.Name,
            Enabled = cloud is not null || template.Enabled,
            Schedule = cloud is null ? template.Clone().Schedule : new() { Type = ScheduleTypes.Manual, CatchUp = false },
            BackupType = BackupTypes.Full,
            Layout = new() { SeparateFolders = true, KeepTopDir = true },
            Filters = new() { Exclude = [], SkipSystem = false, SkipTemp = false },
            Archive = new() { Format = ArchiveFormats.None },
            Verify = new() { EveryRuns = 1 },
            Vss = new() { Enabled = false },
            Retention = new() { Mode = RetentionModes.None },
        };

        // Length-prefixed fields. Omit runtime ids, timestamps, file contents, free space and tool versions.
        using var buffer = new MemoryStream();
        using var facts = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        facts.Write("custos/application/1");
        facts.Write(plan.Kind);
        facts.Write(plan.Root);
        if (cloud is not null)
        {
            facts.Write("settings");
            facts.Write(cloud.SettingsDigest);
        }
        if (inventory.LocalStorage is { } storage)
        {
            facts.Write("local_storage");
            facts.Write(storage.SettingsDigest);
        }
        foreach (string notice in plan.Issues)
        {
            facts.Write("notice");
            facts.Write(notice);
        }
        var mounts = LinuxInventory.ReadMountTable(token) ?? throw new ApplicationPlanException("storage");
        var (links, paths) = Storage(profile, plan, task, targets.Copy(), mounts, facts, token);
        string? user = Database(saved, database, task, credential, mounts, facts, token);
        facts.Flush();
        string fingerprint = Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
        var volumes = task.Sources.Select(s => s.Path).Concat(task.Destinations.Select(d => d.Path))
            .ToDictionary(path => path, path => SourceMounts.Read(path, mounts), StringComparer.Ordinal);
        string[] notices = cloud is not null ? ["nc_offline", "nc_distribution"]
            : inventory.LocalStorage is not null ? ["storage_review"] : plan.Issues;
        return new(new(task, fingerprint, links, notices, paths, volumes, targets), inventory, number, user);
    }

    private static string? Database(TaskDatabaseServer saved, AppDatabase database, TaskDefinition task,
        Func<string, Credential?> credential, MountTable mounts, BinaryWriter facts, CancellationToken token)
    {
        if (saved.BinDir.Length != 0 && !StaticPath(saved.BinDir))
        {
            throw new ApplicationPlanException("database");
        }
        var login = saved.CredentialId is { } id ? credential(id) : null;
        var check = DatabaseAssessment.Metadata(saved, login, mounts, token);
        if (check is not { Configuration: "valid", Tools: { State: "found", Directory: { } bin } }
            || saved.BinDir.Length != 0 && saved.BinDir != bin
            || saved.CredentialId is not null && (login?.Id != saved.CredentialId || string.IsNullOrWhiteSpace(login.User)))
        {
            throw new ApplicationPlanException("database");
        }

        var server = new TaskDatabaseServer
        {
            Id = saved.Id,
            Engine = saved.Engine,
            Host = saved.Host,
            Port = saved.Port ?? DbEngines.DefaultPort(saved.Engine),
            BinDir = Path.TrimEndingDirectorySeparator(bin),
            CredentialId = saved.CredentialId,
            AllDatabases = false,
            Include = [database.Name],
            Exclude = [],
        };
        if (!AppEndpoints.Matches(database, server))
        {
            throw new ApplicationPlanException("database");
        }
        task.DbServers.Add(server);
        facts.Write("database");
        facts.Write(server.Engine);
        facts.Write(server.Host);
        facts.Write(server.Port.Value);
        facts.Write(database.Name);
        facts.Write(server.CredentialId ?? "");
        facts.Write(login?.User ?? "");
        facts.Write(server.BinDir);
        Tool(DbTools.QueryTool(bin, server.Engine));
        Tool(DbTools.DumpTool(bin, server.Engine));
        if (server.Engine == DbEngines.PostgreSql)
        {
            Tool(DbTools.DumpAllTool(bin));
        }
        return login?.User;

        void Tool(string? path)
        {
            if (path is null || LinuxInventory.Resolve(path, mounts, token).Resolved is not { } actual)
            {
                throw new ApplicationPlanException("database");
            }
            facts.Write(path);
            facts.Write(actual);
        }
    }

    private static DbServerInfo Inspect(Draft draft, IBackupPlatform platform, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(draft.Inventory.Nextcloud is null ? 12 : 30));
        try
        {
            budget.Token.ThrowIfCancellationRequested();
            var server = draft.Prepared.Task.DbServers[0];
            var account = server.CredentialId is { } id ? platform.GetDbAccount(id) : null;
            if (account?.User != draft.User || !Directory.Exists(server.BinDir))
            {
                throw new ApplicationPlanException("database");
            }
            var client = platform.CreateDbClient(server, account);
            var info = client.Inspect(budget.Token);
            draft.Inventory.Nextcloud?.CheckDatabase(client, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            return info;
        }
        catch (Exception ex) when (ex is OperationCanceledException or DbException or BackupException or ConfigException
            or IOException or UnauthorizedAccessException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            throw new ApplicationPlanException("database");
        }
    }

    private static (Dictionary<string, string> Links, SortedDictionary<string, string> Paths) Storage(ApplicationProfile profile, ApplicationPlan plan, TaskDefinition task,
        List<TaskDestination> destinations, MountTable mounts, BinaryWriter facts, CancellationToken token)
    {
        if (destinations.Count is 0 or > 32)
        {
            throw new ApplicationPlanException("storage");
        }
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        var roots = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in plan.Paths.OrderBy(p => p.Role, StringComparer.Ordinal).ThenBy(p => p.Path, StringComparer.Ordinal))
        {
            bool file = profile.FileRole(path.Role);
            var fact = Resolve(path.Path, file);
            string target = fact.Resolved!;
            // Literal additions cannot use a link to turn a relative selection into an external source.
            if ((profile.Discovery == ProfileStep.NextcloudConfig || path.Role is "profile_file" or "profile_directory")
                && (fact.Links.Length != 0 || target != path.Path))
            {
                throw new ApplicationPlanException("storage");
            }
            if (target != plan.Root && SnapshotPlan.Inside(plan.Root, target))
            {
                // A content or mail location above the application would silently sweep in its siblings.
                throw new ApplicationPlanException("storage");
            }
            roots[target] = file ? SourceKinds.File : SourceKinds.Folder;
            facts.Write("path");
            facts.Write(path.Role);
            facts.Write(path.Path);
            facts.Write(target);
            foreach (string link in fact.Links)
            {
                string to = Resolve(link, file: false).Resolved!;
                if (SnapshotPlan.Inside(link, to) || links.TryGetValue(link, out string? previous) && previous != to)
                {
                    throw new ApplicationPlanException("storage");
                }
                links[link] = to;
                facts.Write("link");
                facts.Write(link);
                facts.Write(to);
            }
        }

        // Never broaden sibling paths into their common parent. In ordinal order an ancestor precedes its children.
        var trees = new List<string>();
        var physical = new List<(uint Major, uint Minor, string Path)>();
        foreach (var (path, kind) in roots)
        {
            if (!Selected(path))
            {
                Tree(path);
                task.Sources.Add(new() { Id = new Guid(Hash(path).AsSpan(0, 16)).ToString("D"), Path = path, Kind = kind });
            }
        }
        if (trees.Count == 0 || links.Any(pair => Selected(pair.Key) && !Selected(pair.Value)))
        {
            throw new ApplicationPlanException("storage");
        }
        var ids = new HashSet<Guid>();
        foreach (var destination in destinations)
        {
            if (destination.Kind != DestinationKinds.Local || destination.ProtectsFiles
                || !Guid.TryParseExact(destination.Id, "D", out var id) || id == Guid.Empty || !ids.Add(id)
                || Resolve(destination.Path, file: false) is not { Resolved: { } path, Links: [] }
                || profile.Discovery == ProfileStep.NextcloudConfig && Overlap(path, plan.Root))
            {
                throw new ApplicationPlanException("storage");
            }
            Tree(path);
            task.Destinations.Add(new() { Id = destination.Id, Path = path, SpeedLimitKbps = destination.SpeedLimitKbps });
        }
        return (links, roots);

        bool Selected(string path) => trees.Exists(root => SnapshotPlan.Inside(path, root));

        PathFact Resolve(string path, bool file)
        {
            if (!StaticPath(path) || LinuxInventory.Resolve(path, mounts, token) is not { Resolved: { } target, MountId: > 0 } fact
                || !StaticPath(target) || Native.InspectMode(target, out _) is not { } mode || (mode & 0xf000) != (file ? 0x8000 : 0x4000))
            {
                throw new ApplicationPlanException("storage");
            }
            return fact;
        }

        void Tree(string path)
        {
            if (trees.Exists(other => Overlap(path, other)) || Overlap(path, CustosInfo.DataDirectory)
                || Overlap(path, CustosInfo.LogsDirectory) || mounts.Of(path) is not { } own)
            {
                throw new ApplicationPlanException("storage");
            }
            trees.Add(path);
            facts.Write("tree");
            facts.Write(path);
            Volume(path, own);
            foreach (var nested in mounts.Below(path))
            {
                if (MountTable.IsSystem(nested.FileSystem) || DataFolders.IsMountFolder(nested.MountPoint)
                    || Path.GetFileName(nested.MountPoint).StartsWith(ShadowCopies.BtrfsPrefix, StringComparison.Ordinal))
                {
                    throw new ApplicationPlanException("storage");
                }
                Volume(nested.MountPoint, nested);
            }
        }

        void Volume(string path, MountEntry mount)
        {
            token.ThrowIfCancellationRequested();
            // Same device and overlapping paths within that device also catch aliases through bind mounts.
            // These device numbers are valid only for this check, never as durable identities.
            string offset = path == mount.MountPoint ? mount.Root : Path.Combine(mount.Root, Path.GetRelativePath(mount.MountPoint, path));
            if (physical.Count >= 256 || mount.FileSystem is not ("ext2" or "ext3" or "ext4" or "xfs" or "btrfs" or "zfs"
                    or "f2fs" or "overlay" or "tmpfs" or "ramfs" or "squashfs")
                || physical.Exists(p => p.Major == mount.Major && p.Minor == mount.Minor && Overlap(p.Path, offset)))
            {
                throw new ApplicationPlanException("storage");
            }
            physical.Add((mount.Major, mount.Minor, offset));
            facts.Write("mount");
            facts.Write(mount.MountPoint);
            facts.Write(SourceMounts.Describe(mount).Identity);
        }
    }

    private static bool StaticPath(string path) => AnalysisRequest.ValidRoot(path) && !PathVariables.HasVariables(path);
    private static bool Overlap(string a, string b) => SnapshotPlan.Inside(a, b) || SnapshotPlan.Inside(b, a);
    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
