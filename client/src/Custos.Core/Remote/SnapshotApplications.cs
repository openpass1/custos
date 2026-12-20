namespace Custos.Core.Remote;

/// <summary>One result per approved root in order. The database is an index into the local
/// permission, never a new name, path or destination supplied by the remote host.</summary>
public sealed record HelperApplication(string State, int DatabaseIndex = -1, bool DefaultUploads = false);

#if !CUSTOS_LEGACY
internal static class SnapshotApplications
{
    internal const string Command = "snapshot-applications-v2";
    private static ReadOnlySpan<byte> Magic => "CUSTOS-WORDPRESS-1\n"u8;
    private static readonly string[] States = ["missing", "excluded", "unsafe", "outside", "database", "matched", "unapproved"];

    // Even an exclusion of a descendant can hide site data. Do not inspect this root at all.
    // SQLite files are excluded from tar by the helper, independently of the visible masks.
    internal static bool Excluded(SnapshotScope? scope, int index) => scope is not null &&
        (scope.Excludes.Any(path => path.StartsWith(scope.Roots[index] + "/", StringComparison.Ordinal))
            || SnapshotScope.Sqlite(scope.Engine) && scope.Databases.Any(path =>
                path.StartsWith(scope.Roots[index] + "/", StringComparison.Ordinal)));

    internal static int Size(SnapshotScope? scope) => Magic.Length + 32 + 3 * (scope?.Roots.Length ?? 1);

    internal static byte[] Encode(ReadOnlySpan<byte> pin, SnapshotScope? scope, HelperApplication[] rows)
    {
        if (pin.Length != 32 || rows.Length != (scope?.Roots.Length ?? 1))
        {
            throw new InvalidDataException();
        }
        byte[] data = new byte[Size(scope)];
        Magic.CopyTo(data);
        pin.CopyTo(data.AsSpan(Magic.Length));
        int offset = Magic.Length + 32;
        foreach (var row in rows)
        {
            data[offset++] = checked((byte)Array.IndexOf(States, row.State));
            data[offset++] = checked((byte)(row.DatabaseIndex + 1));
            data[offset++] = row.DefaultUploads ? (byte)1 : (byte)0;
        }
        return data;
    }

    internal static HelperApplication[] Decode(ReadOnlySpan<byte> data, ReadOnlySpan<byte> pin, SnapshotScope? scope)
    {
        if (pin.Length != 32 || data.Length != Size(scope) || !data.StartsWith(Magic)
            || !data.Slice(Magic.Length, 32).SequenceEqual(pin))
        {
            throw new InvalidDataException();
        }
        int offset = Magic.Length + 32;
        var rows = new HelperApplication[scope?.Roots.Length ?? 1];
        for (int i = 0; i < rows.Length; i++)
        {
            int state = data[offset++];
            int index = data[offset++] - 1;
            byte assumed = data[offset++];
            if (state >= States.Length || (States[state] == "excluded") != Excluded(scope, i)
                || (States[state] == "matched"
                    ? scope is not { Engine: "mysql" or "mariadb" } || index < 0 || index >= scope.Databases.Length || assumed > 1
                    : index != -1 || assumed != 0))
            {
                throw new InvalidDataException();
            }
            rows[i] = new(States[state], index, assumed == 1);
        }
        return rows;
    }
}
#endif
