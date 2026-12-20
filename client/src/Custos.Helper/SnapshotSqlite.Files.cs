using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Remote;
using Custos.Service.Platform;
using static Custos.Helper.PinnedFiles;

namespace Custos.Helper;

internal static partial class SnapshotSqlite
{
    private const long InputLimit = SnapshotScope.MaxSqliteBytes;

    private static IOException Error(SnapshotStatus status = SnapshotStatus.DatabaseFailed) =>
        new("The SQLite copy could not be verified.") { Data = { [typeof(SnapshotStatus)] = status } };

    private sealed record Source(string Id, FileStream Database, FileStream? Wal) : IDisposable
    {
        public void Dispose()
        {
            Database.Dispose();
            Wal?.Dispose();
        }
    }

    private static Source Open(string view, string path, string approved, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var parent = Parent(view, path, token);
        string name = Path.GetFileName(path);
        using var main = Entry(parent, name, token) ?? throw Error(SnapshotStatus.SourceChanged);
        using var wal = Entry(parent, name + "-wal", token);
        using var shm = Entry(parent, name + "-shm", token);
        using var journal = Entry(parent, name + "-journal", token);
        var stat = Regular(main);
        long walLength = wal is null ? 0 : Regular(wal).Length;
        if (shm is not null)
        {
            _ = Regular(shm);
        }
        if (stat.Length < 512 || stat.Length > InputLimit || walLength > InputLimit - stat.Length
            || journal is not null && Regular(journal).Length != 0)
        {
            throw Error();
        }

        string identity = string.Create(CultureInfo.InvariantCulture,
            $"custos-helper-sqlite-1\0{approved}\0{stat.Uid}:{stat.Gid}:{stat.Inode}:{stat.Birth}:{stat.BirthNs}");
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var database = Native.OpenRegularFile(main, SnapshotWire.BlockLimit, randomAccess: true);
        try
        {
            Span<byte> header = stackalloc byte[16];
            database.ReadExactly(header);
            database.Position = 0;
            if (!header.SequenceEqual("SQLite format 3\0"u8))
            {
                throw Error();
            }
            return new Source(id, database, wal is null || walLength == 0 ? null : Native.OpenRegularFile(wal, SnapshotWire.BlockLimit));
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    internal static string[] Resolve(SnapshotScope scope, CancellationToken token)
    {
        scope.Validate(scope.Roots?.FirstOrDefault() ?? "");
        if (!SnapshotScope.Sqlite(scope.Engine))
        {
            throw new InvalidDataException();
        }
        Probe(token);
        string[] ids = new string[scope.Databases.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            using var source = Open("/", scope.Databases[i], scope.Databases[i], token);
            ids[i] = source.Id;
        }
        return ids;
    }
}
