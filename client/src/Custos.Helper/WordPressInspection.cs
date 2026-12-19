using System.Text;
using Custos.Core.Remote;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Helper;

/// <summary>No directory search, PHP execution, database credentials or path from the SSH peer.
/// Probe a fixed filename directly under each authorised root, with the same parser as the agent.</summary>
internal static class WordPressInspection
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Describe(string id, SourcePolicy policy, byte[] hash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        policy.Validate();
        StrictLvmSnapshot.CheckForInspection(policy);
        // Only a possible match can trigger the existing, policy-bound database inventory.
        var socket = new Lazy<string>(() => SnapshotDatabases.VerifiedMySqlSocket(policy, token));
        var rows = Inspect(policy, () => socket.Value, token);
        policy.CheckLive();
        return SnapshotApplications.Encode(SnapshotWire.BoundHash(id, hash), policy.Scope, rows);
    }

    internal static HelperApplication[] Inspect(SourcePolicy policy, Func<string> verifiedSocket, CancellationToken token)
    {
        policy.Validate();
        var roots = policy.SelectedRoots;
        var rows = new HelperApplication[roots.Length];
        for (int i = 0; i < roots.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            rows[i] = SnapshotApplications.Excluded(policy.Scope, i)
                ? new("excluded")
                : InspectRoot(roots[i], policy.Scope, verifiedSocket, token);
        }
        return rows;
    }

    private static HelperApplication InspectRoot(string root, SnapshotScope? scope, Func<string> verifiedSocket, CancellationToken token)
    {
        AppDefinition site;
        try
        {
            const string name = "wp-config.php";
            using var parent = PinnedFiles.OpenDirectory("/", root, token);
            using var file = PinnedFiles.Entry(parent, name, token);
            if (file is null)
            {
                return new("missing");
            }

            var before = Native.ChangeStamp(file);
            long length = PinnedFiles.Regular(file).Length;
            if (length is <= 0 or > 256 * 1024)
            {
                return new("unsafe");
            }
            using var input = Native.OpenRegularFile(file, 4096);
            byte[] data = new byte[length];
            input.ReadExactly(data);
            if (input.ReadByte() != -1 || Native.ChangeStamp(file) != before)
            {
                return new("unsafe");
            }
            site = WordPressConfig.Parse(root, Utf8.GetString(data));
            if (site.Issues.Any(issue => issue is not ("wp_uploads_default" or "wp_database_unknown")))
            {
                return new("unsafe");
            }

            // Do not probe a second site even when it happens to be another approved root.
            if (site.Paths.Any(path => path.Role == "site" ? path.Path != root
                : !path.Path.StartsWith(root + "/", StringComparison.Ordinal)))
            {
                return new("outside");
            }
            foreach (var path in site.Paths.Where(path => path.Role is "content" or "uploads"))
            {
                using var directory = PinnedFiles.OpenDirectory("/", path.Path, token);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new("unsafe");
        }

        // localhost alone may select another socket in php.ini. TCP, DNS, a default socket
        // and a different name are not evidence that the pinned export covers this site.
        if (site.Database is not { Family: "mysql" } db)
        {
            return new("database");
        }
        int index = scope is { Engine: "mysql" or "mariadb" } ? Array.IndexOf(scope.Databases, db.Name) : -1;
        if (index < 0)
        {
            return new("unapproved");
        }
        return db is { Host: "localhost", Socket: { } socket }
            && (db.Port is null || db.Port == scope!.Port) && verifiedSocket() == socket
            ? new("matched", index, site.Issues.Contains("wp_uploads_default", StringComparer.Ordinal))
            : new("database");
    }
}
