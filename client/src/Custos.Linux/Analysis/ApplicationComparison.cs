using System.Text.Json;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Analysis;

// A local, user-selected reference for manual review. Neither the file nor its paths are ever
// sent to the service, followed as inputs or applied to a task.
internal static class ApplicationComparison
{
    internal static AnalysisReport? Load(string path)
    {
        try
        {
            using var pinned = Native.open(Path.GetFullPath(path), Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
            if (pinned.IsInvalid || Native.Stat(pinned) is not { } stat || (stat.Mode & 0xf000) != 0x8000)
            {
                return null;
            }
            using var stream = Native.OpenRegularFile(pinned, 4096);
            if (stream.Length is <= 0 or > 16 * 1024 * 1024)
            {
                return null;
            }
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            var baseline = JsonSerializer.Deserialize(bytes, AnalysisJson.Default.AnalysisReport);
            if (baseline is not { SchemaVersion: 1, Applications: { Incomplete: false } review,
                Storage: { State: "found", Paths: { Length: <= 160 } facts, Volumes: { Length: <= 256 } volumes } }
                || review.WordPress is not { Length: <= ApplicationInventory.MaxSites }
                || review.Plans is not { Length: <= ApplicationInventory.MaxSites + 1 }
                || !ValidDiscovery(review)
                || review.Plans.Any(p => p is null || (p.Installed is null ? ProfileCatalog.Find(p.Kind) is not { IsStrict: false }
                    : review.Discover is null || !ProfileCatalog.IsExternalPin(p.Kind, p.Installed))
                    || p.Kind == "nextcloud" && review.Discover is null
                    || !AnalysisRequest.ValidRoot(p.Root) || p.Paths is not { Length: <= 16 }
                    || p.Paths.Any(a => a is null || !AnalysisRequest.ValidRoot(a.Path)) || p.Issues is null)
                || review.Plans.DistinctBy(p => (p.Kind, p.Root)).Count() != review.Plans.Length
                || facts.Any(f => f is null || f.Path is null)
                || volumes.Any(v => v is null || !AnalysisRequest.ValidPath(v.MountPoint) || v.Root is null
                    || string.IsNullOrEmpty(v.FileSystem) || string.IsNullOrEmpty(v.Identity)))
            {
                return null;
            }
            return baseline;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static bool ValidDiscovery(ApplicationReview review)
    {
        if (review.Discover is not { } selected)
        {
            return review.SearchRoots is null && review.Plans.All(p => p is { Evidence: null });
        }
        return ApplicationDiscovery.ValidRoots(selected) && review.Sites is null && review.Dovecot is null
            && review.WordPress.Length == 0 && review.SearchRoots is { } roots
            && ApplicationDiscovery.Roots(selected).SequenceEqual(roots, StringComparer.Ordinal)
            && review.Plans.All(p => p is { Evidence.Length: > 0 and <= 4 }
                && p.Evidence.All(marker => marker is { Length: > 0 and <= 512 })
                && roots.Any(root => p.Root == root || Path.GetDirectoryName(p.Root) == root));
    }

    internal static bool SameScope(AnalysisRequest request, ApplicationReview review) =>
        (request.Discover is { } selected
            ? review.Discover is not null && (review.Discover.Length == 0) == (selected.Length == 0)
                && review.SearchRoots is { } roots && ApplicationDiscovery.Roots(selected).SequenceEqual(roots, StringComparer.Ordinal)
            : review.Discover is null)
        && request.Sites == review.Sites && request.Dovecot == review.Dovecot &&
        request.WordPress.ToHashSet(StringComparer.Ordinal).SetEquals(review.WordPress);

    internal static AnalysisReport Compare(AnalysisReport previous, AnalysisReport current)
    {
        var before = previous.Applications!;
        var after = current.Applications!;
        var changes = new List<PlanChange>();
        var plans = new List<ApplicationPlan>();
        foreach (var plan in after.Plans)
        {
            var old = before.Plans.FirstOrDefault(p => p.Kind == plan.Kind && p.Root == plan.Root);
            if (old is null)
            {
                changes.Add(new(plan.Kind, plan.Root, "added"));
                plans.Add(plan.State == "blocked" ? plan : plan with { State = "added" });
                continue;
            }

            var differences = new HashSet<PlanChange>();
            void Change(string reason, string? path = null) => differences.Add(new(plan.Kind, plan.Root, reason, path));

            if (old.Installed != plan.Installed)
            {
                Change("profile_changed");
            }
            if (!(old.Evidence ?? []).SequenceEqual(plan.Evidence ?? [], StringComparer.Ordinal))
            {
                Change("marker_changed");
            }
            if (old.Database != plan.Database)
            {
                Change("database_changed");
            }
            if (old.Binding != plan.Binding)
            {
                Change("binding_changed");
            }
            if (!old.Issues.ToHashSet(StringComparer.Ordinal).SetEquals(plan.Issues))
            {
                Change("observations_changed");
            }

            foreach (var removed in old.Paths.Except(plan.Paths))
            {
                Change("path_removed", removed.Path);
            }
            foreach (var added in plan.Paths.Except(old.Paths))
            {
                Change("path_added", added.Path);
            }
            foreach (var path in plan.Paths.Intersect(old.Paths))
            {
                var a = previous.Storage.Paths.FirstOrDefault(p => p.Path == path.Path);
                var b = current.Storage.Paths.FirstOrDefault(p => p.Path == path.Path);
                if (b?.Resolved is null || current.Storage.State != "found")
                {
                    Change("path_unconfirmed", path.Path);
                    continue;
                }
                if (a?.Resolved != b.Resolved)
                {
                    Change("target_changed", path.Path);
                    continue;
                }

                // Compare both the containing filesystem and all nested mounts. Mount IDs
                // only join facts within one observation, never across boots or remounts.
                var prior = Volumes(previous.Storage, a);
                var now = Volumes(current.Storage, b);
                foreach (var volume in prior)
                {
                    var found = now.FirstOrDefault(v => v.MountPoint == volume.MountPoint);
                    if (found is null)
                    {
                        // The empty directory can still resolve successfully on a parent filesystem.
                        var parent = now.Where(v => SnapshotPlan.Inside(volume.MountPoint, v.MountPoint))
                            .MaxBy(v => v.MountPoint.Length);
                        differences.Add(new(plan.Kind, plan.Root, "mount_missing", volume.MountPoint, volume, parent));
                    }
                    else if (volume.Identity != found.Identity)
                    {
                        differences.Add(new(plan.Kind, plan.Root, "mount_replaced", volume.MountPoint, volume, found));
                    }
                }
                foreach (var volume in now.Where(v => !prior.Any(p => p.MountPoint == v.MountPoint)))
                {
                    differences.Add(new(plan.Kind, plan.Root, "mount_added", volume.MountPoint, Actual: volume));
                }
            }

            changes.AddRange(differences);
            string state = plan.State == "blocked" || differences.Any(d => d.Change is "mount_missing" or "mount_replaced" or "path_unconfirmed" or "path_removed")
                ? "blocked" : differences.Count != 0 ? "changed" : "unchanged";
            plans.Add(plan with { State = state });
        }
        foreach (var old in before.Plans.Where(p => !after.Plans.Any(a => a.Kind == p.Kind && a.Root == p.Root)))
        {
            // Recognizing an application at a search root suppresses descent into
            // that tree. Its previously visible children may still be there.
            bool skipped = after.SearchRoots is { } roots && !roots.Contains(old.Root, StringComparer.Ordinal)
                && after.Plans.Any(p => p.Root == Path.GetDirectoryName(old.Root));
            changes.Add(new(old.Kind, old.Root, after.Incomplete || skipped ? "not_observed" : "removed"));
        }
        return current with { Applications = after with { Plans = [.. plans], Changes = [.. changes] } };
    }

    private static VolumeFact[] Volumes(StorageInventory storage, PathFact path) =>
        [.. storage.Volumes.Where(v => v.MountId == path.MountId || SnapshotPlan.Inside(v.MountPoint, path.Resolved!))];
}
