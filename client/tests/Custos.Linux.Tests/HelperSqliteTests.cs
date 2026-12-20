extern alias SshHelper;

using System.Buffers.Binary;
using System.Security.Cryptography;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Databases = SshHelper::Custos.Helper.SnapshotDatabases;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Scope = SshHelper::Custos.Core.Remote.SnapshotScope;
using Sqlite = SshHelper::Custos.Helper.SnapshotSqlite;
using Status = SshHelper::Custos.Core.Remote.SnapshotStatus;

namespace Custos.Linux.Tests;

/// <summary>Actual SQLite files in an isolated Linux namespace. No service or application data.</summary>
[Collection(HelperLabGroup.Name)]
public sealed class HelperSqliteTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly byte[] Pin = SHA256.HashData("sqlite-test-grant"u8);
    private const string Work = Scope.SqliteWork + "/work";

    [Fact]
    public void Budget_leaves_room_for_both_images_and_a_reserve()
    {
        const long mib = 1L << 20;
        Assert.False(Sqlite.Fits(long.MaxValue, 0));
        Assert.False(Sqlite.Fits(16 * 1024 * mib, Scope.MaxSqliteBytes + 1));
        Assert.False(Sqlite.Fits(320 * mib, 512));
        Assert.False(Sqlite.Fits(512 * mib, 97 * mib));
        Assert.True(Sqlite.Fits(512 * mib, 96 * mib));
        Assert.True(Sqlite.Fits(3072 * mib, Scope.MaxSqliteBytes));
    }

    private static (Policy Policy, string File) Create(string mode)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_SQLITE_LAB") == "1", "Only in the disposable SQLite lab.");
        Assert.True(TestPlace.IsRoot && !TestPlace.Installed);
        Assert.Equal("tmpfs", MountTable.Read().At("/var/tmp")?.FileSystem);
        string view = TestPlace.NewFolder("helper-sqlite");
        string root = Directory.CreateDirectory(Path.Combine(view, "данные")).FullName;
        string file = Path.Combine(root, "Офис №1.db");
        Disks.Run("python3", "-I", "-S", "-c", """
            import shutil, sqlite3, sys
            target, mode = sys.argv[1:]
            seed = target+'.seed'
            db = sqlite3.connect(seed)
            db.execute('pragma page_size=4096')
            if mode != 'delete':
                assert db.execute('pragma journal_mode=wal').fetchone() == ('wal',)
                db.execute('pragma wal_autocheckpoint=0')
            db.execute('create table marker(name text,payload blob)')
            if mode == 'restart':
                assert db.execute('pragma wal_checkpoint(truncate)').fetchone() == (0,0,0)
            db.execute("insert into marker values('before', zeroblob(200000))")
            db.commit()
            if mode != 'delete':
                if mode == 'restart':
                    status, frames, done = db.execute('pragma wal_checkpoint(restart)').fetchone()
                    assert status == 0 and frames == done and frames > 5
                else:
                    assert db.execute('pragma wal_checkpoint(truncate)').fetchone() == (0,0,0)
                if mode not in ('spill-only','header'):
                    db.execute("insert into marker values('committed', zeroblob(300))")
                    db.commit()
                if mode.startswith('spill') or mode == 'header':
                    db.execute('pragma cache_size=3')
                    db.execute("insert into marker values('pending', zeroblob(500000))")
                    with open(seed+'-wal','rb') as wal:
                        assert wal.seek(-4120,2) > 32 and int.from_bytes(wal.read(4),'big') > 0
                        assert wal.read(4) == bytes(4)
                shutil.copyfile(seed+'-wal',target+'-wal')
                if mode == 'header':
                    with open(target+'-wal','r+b') as wal:
                        wal.truncate(32)
                shutil.copyfile(seed+'-shm',target+'-shm')
            shutil.copyfile(seed,target)
            db.close()
            """, file, mode);
        var scope = new Scope([root], [], "sqlite", 0, [file]);
        var policy = new Policy(view, root, "ext4", "test-origin", 16, 45)
        {
            Scope = scope,
            DatabaseIds = Databases.Resolve(scope, Token),
        };
        return (policy, file);
    }

    [Theory]
    [InlineData("delete", "before")]
    [InlineData("wal", "before,committed")]
    [InlineData("spill", "before,committed")]
    [InlineData("spill-only", "before")]
    [InlineData("restart", "before,committed")]
    [InlineData("header", "before")]
    public async Task Backup_includes_only_committed_rows_and_does_not_change_any_source_byte(string mode, string expected)
    {
        var (policy, file) = Create(mode);
        var originals = Directory.GetFiles(policy.Root).ToDictionary(path => path, File.ReadAllBytes);
        Databases.Verify(policy, Token);
        using var wire = new MemoryStream();
        await Sqlite.ExportAsync(policy.Mount, policy, Pin, (bytes, _) => wire.Write(bytes), Token);
        var data = Read(wire.ToArray(), policy, committed: true);
        Assert.True(SnapshotDatabaseClient.ValidSqlite(data, data.Length));
        string restored = Path.Combine(policy.Mount, "received.sqlite");
        File.WriteAllBytes(restored, data);
        string result = Disks.Run("python3", "-I", "-S", "-c", """
            import sqlite3, sys
            db = sqlite3.connect('file:'+sys.argv[1]+'?mode=ro', uri=True)
            assert db.execute('pragma journal_mode').fetchone() == ('delete',)
            assert db.execute('pragma integrity_check').fetchall() == [('ok',)]
            print(','.join(r[0] for r in db.execute('select name from marker order by rowid')))
            db.close()
            """, restored);
        Assert.Equal(expected, result.Trim());
        Assert.False(File.Exists(restored + "-wal"));
        Assert.Equal(originals.Count, Directory.GetFiles(policy.Root).Length);
        foreach (var (path, content) in originals)
        {
            Assert.Equal(content, File.ReadAllBytes(path));
        }
        Assert.False(Directory.Exists(Work));
    }

    [Fact]
    public async Task A_broken_wal_hot_journal_or_corrupt_main_does_not_fall_back_to_an_older_copy()
    {
        var (policy, file) = Create("wal");
        string wal = file + "-wal";
        byte[] intact = File.ReadAllBytes(wal);
        async Task RejectAsync()
        {
            using var wire = new MemoryStream();
            await Assert.ThrowsAsync<IOException>(() => Sqlite.ExportAsync(policy.Mount, policy, Pin, (bytes, _) => wire.Write(bytes), Token));
            Assert.Equal(0, wire.Length);
            Assert.False(Directory.Exists(Work));
        }
        File.WriteAllBytes(wal, intact[..^1]);
        await RejectAsync();
        foreach (int i in new[] { 24, 40, intact.Length - 1 })
        {
            byte[] damaged = [.. intact];
            damaged[i] ^= 0x7f;
            File.WriteAllBytes(wal, damaged);
            await RejectAsync();
        }
        File.WriteAllBytes(wal, intact);
        File.WriteAllText(file + "-journal", "rollback");
        await RejectAsync();
        File.Delete(file + "-journal");
        byte[] main = File.ReadAllBytes(file);
        File.WriteAllBytes(file, main[..^1]);
        await RejectAsync();
    }

    [Fact]
    public async Task Restart_does_not_make_salt_or_checksum_errors_in_the_old_tail_acceptable()
    {
        var (policy, file) = Create("restart");
        string path = file + "-wal";
        const int frame = 4096 + 24;
        const int lastGeneration = 32 + frame;
        byte[] intact = File.ReadAllBytes(path);
        // Fixture has one new frame followed by a checkpointed transaction.
        Assert.True(intact.AsSpan(16, 8).SequenceEqual(intact.AsSpan(32 + 8, 8)));
        Assert.False(intact.AsSpan(16, 8).SequenceEqual(intact.AsSpan(lastGeneration + 8, 8)));
        foreach (int i in new[] { 8, 16, 24, frame + 8, frame + 24 })
        {
            byte[] damaged = [.. intact];
            if (i == frame + 8)
            {
                intact.AsSpan(16, 8).CopyTo(damaged.AsSpan(lastGeneration + i));
            }
            else
            {
                damaged[lastGeneration + i] ^= 0x7f;
            }
            File.WriteAllBytes(path, damaged);
            using var wire = new MemoryStream();
            await Assert.ThrowsAsync<IOException>(() => Sqlite.ExportAsync(policy.Mount, policy, Pin, (bytes, _) => wire.Write(bytes), Token));
            Assert.Equal(0, wire.Length);
            Assert.False(Directory.Exists(Work));
        }
    }

    [Fact]
    public async Task An_alias_of_the_database_or_a_sidecar_and_replaced_inodes_are_refused()
    {
        var (policy, file) = Create("wal");
        string alias = file + ".alias";
        foreach (string path in new[] { file, file + "-wal", file + "-shm" })
        {
            Disks.Run("ln", path, alias);
            Assert.Throws<IOException>(() => Databases.Verify(policy, Token));
            File.Delete(alias);
            File.Move(path, alias);
            File.CreateSymbolicLink(path, alias);
            Assert.Throws<IOException>(() => Databases.Verify(policy, Token));
            File.Delete(path);
            File.Move(alias, path);
        }
        using var wire = new MemoryStream();
        var refused = await Assert.ThrowsAsync<IOException>(() => Databases.ExportAsync(policy, Pin,
            policy.DatabaseIds![0], (bytes, _) => wire.Write(bytes), Token));
        Assert.Equal(Status.Refused, refused.Data[typeof(Status)]);
        // Even a changed second database must stop the first image before its header.
        string other = file + ".other";
        File.Copy(file, other);
        var both = policy.Scope! with { Databases = [file, other] };
        var pair = policy with { Scope = both, DatabaseIds = Databases.Resolve(both, Token) };
        File.Move(other, alias);
        File.Copy(alias, other);
        var changed = await Assert.ThrowsAsync<IOException>(() =>
            Sqlite.ExportAsync(pair.Mount, pair, Pin, (bytes, _) => wire.Write(bytes), Token));
        Assert.Equal(Status.SourceChanged, changed.Data[typeof(Status)]);
        Assert.Equal(0, wire.Length);
    }

    [Fact]
    public async Task Cancellation_withholds_the_receipt_and_recovery_only_removes_known_private_files()
    {
        var (policy, _) = Create("wal");
        using var wire = new MemoryStream();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Sqlite.ExportAsync(policy.Mount, policy, Pin, (bytes, _) =>
            {
                wire.Write(bytes);
                if (wire.Length > SnapshotWire.SqliteMagic.Length + Pin.Length + sizeof(int))
                {
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                        File.GetUnixFileMode(Scope.SqliteWork));
                    Sqlite.Recover(); // The timer must skip an active copy.
                    Assert.True(File.Exists(Work + "/main"));
                    stop.Cancel();
                }
            }, stop.Token));
        Assert.NotEmpty(Read(wire.ToArray(), policy, committed: false));
        Assert.False(Directory.Exists(Work));

        // Simulate an interrupted copy using only this lab's freshly marked private area.
        Disks.Run("python3", "-I", "-S", "-c", """
            import os, sys
            os.umask(0o077)
            os.mkdir(sys.argv[1])
            os.chdir(sys.argv[1])
            os.chown('.',65534,65534)
            with open('main','xb') as f:
                f.write(b'private')
            os.chown('main',65534,65534)
            os.symlink('../owner','copy')
            """, Work);
        var error = Assert.Throws<IOException>(Sqlite.Recover);
        Assert.Equal(Status.CleanupFailed, error.Data[typeof(Status)]);
        Assert.True(File.Exists(Scope.SqliteWork + "/owner"));
        Assert.True(File.Exists(Work + "/copy"));
        File.Delete(Work + "/copy");
        Sqlite.Recover();
        Assert.False(Directory.Exists(Work));
    }

    private static byte[] Read(ReadOnlySpan<byte> wire, Policy policy, bool committed)
    {
        Assert.True(wire.StartsWith(SnapshotWire.SqliteMagic));
        wire = wire[SnapshotWire.SqliteMagic.Length..];
        byte[] pin = SnapshotWire.SqlitePin(Pin, policy.DatabaseIds![0]);
        Assert.True(wire.StartsWith(pin));
        wire = wire[pin.Length..];
        using var data = new MemoryStream();
        while (wire.Length > 0)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(wire);
            wire = wire[sizeof(int)..];
            if (length == 0)
            {
                Assert.True(committed);
                Assert.Equal(data.Length, BinaryPrimitives.ReadInt64BigEndian(wire));
                Assert.Equal(SHA256.HashData(data.ToArray()), wire[sizeof(long)..].ToArray());
                return data.ToArray();
            }
            Assert.InRange(length, 1, SnapshotWire.BlockLimit);
            data.Write(wire[..length]);
            wire = wire[length..];
        }
        Assert.False(committed);
        return data.ToArray();
    }
}
