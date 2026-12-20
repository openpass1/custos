using Custos.Helper;

namespace Custos.Service.Platform;

internal static partial class StrictLvmSnapshot
{
    private const string OwnerProperty = "org.custos:helper";

    private static string QueryZfs(params string[] arguments)
    {
        var (code, _) = Tool.Run("zfs", arguments, out string output, TimeSpan.FromMinutes(1));
        if (code != 0 || output.Length == 0 || output.Contains('\uFFFD', StringComparison.Ordinal))
        {
            throw new IOException("Cannot verify ZFS metadata.");
        }
        return output.TrimEnd('\n');
    }

    private static void CheckDatasetName(string dataset)
    {
        // A single, literal filesystem name. In particular no option, snapshot, bookmark,
        // comma list or snapshot range may reach zfs destroy.
        if (dataset.Length is 0 or > 255 || !char.IsAsciiLetter(dataset[0])
            || dataset.Split('/').Any(s => s is "" or "." or ".."
                || !s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':')))
        {
            throw new IOException("Invalid ZFS dataset name.");
        }
    }

    private static void CheckZfs(Lease lease, SourcePolicy? policy)
    {
        string dataset = lease.OriginName;
        CheckDatasetName(dataset);
        var roots = policy?.SelectedRoots;
        bool found = false;
        string listing = QueryZfs("list", "-H", "-p", "-r", "-t", "filesystem", "-o", "name,guid,mountpoint", dataset);
        foreach (string line in listing.Split('\n'))
        {
            string[] fields = line.Split('\t');
            if (fields.Length != 3 || !SourcePolicy.IsZfsGuid(fields[1]))
            {
                throw new IOException("Invalid ZFS filesystem information.");
            }
            if (fields[0] == dataset)
            {
                if (found || fields[1] != lease.OriginUuid || fields[2] != lease.Mount)
                {
                    throw new IOException("The ZFS dataset or its mount point changed.");
                }
                found = true;
            }
            else if (roots is not null)
            {
                // Include unmounted children. They would be invisible in mountinfo and
                // cannot be part of a non-recursive ZFS snapshot.
                string path = fields[2];
                if (!fields[0].StartsWith(dataset + "/", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path)
                    || roots.Any(root => path == root || path.StartsWith(root + "/", StringComparison.Ordinal)
                        || root.StartsWith(path + "/", StringComparison.Ordinal)))
                {
                    throw SourcePolicy.CoverageError(policy?.Scope is not null);
                }
            }
        }
        if (!found)
        {
            throw new IOException("ZFS origin not found.");
        }
    }

    private static void CreateZfs(Lease lease) =>
        RunChecked("zfs", ["snapshot", "-o", OwnerProperty + "=" + lease.Id, lease.DatasetSnapshot]);

    private static string ZfsIdentity(Lease lease)
    {
        string owner = QueryZfs("get", "-H", "-p", "-o", "value,source", OwnerProperty, lease.DatasetSnapshot);
        string guid = QueryZfs("get", "-H", "-p", "-o", "value", "guid", lease.DatasetSnapshot);
        if (owner != lease.Id + "\tlocal" || !SourcePolicy.IsZfsGuid(guid) || guid == lease.OriginUuid)
        {
            throw new IOException("Unrecognized ZFS snapshot.");
        }
        return guid;
    }

    private static void ConfirmZfsAbsent(Lease lease)
    {
        string listing = QueryZfs("list", "-H", "-p", "-d", "1", "-t", "filesystem,snapshot", "-o", "name,guid", lease.OriginName);
        string[] entries = listing.Split('\n');
        if (!entries.Contains(lease.OriginName + "\t" + lease.OriginUuid, StringComparer.Ordinal)
            || entries.Any(line => line.StartsWith(lease.DatasetSnapshot + "\t", StringComparison.Ordinal)
                || line.EndsWith("\t" + lease.SnapshotUuid, StringComparison.Ordinal)))
        {
            throw new IOException("ZFS snapshot removal was not confirmed.");
        }
    }

    private static void DeleteZfs(Lease lease)
    {
        if (ZfsIdentity(lease) != lease.SnapshotUuid)
        {
            throw new IOException("The ZFS snapshot was replaced.");
        }
        // Never recursive, deferred or forced. A held or cloned snapshot is a cleanup error.
        RunChecked("zfs", ["destroy", lease.DatasetSnapshot]);
        ConfirmZfsAbsent(lease);
    }
}
