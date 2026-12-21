extern alias SshHelper;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Model;
using Custos.Core.Remote;
using Databases = SshHelper::Custos.Helper.SnapshotDatabases;
using Inspection = SshHelper::Custos.Helper.WordPressInspection;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Scope = SshHelper::Custos.Core.Remote.SnapshotScope;
using Status = SshHelper::Custos.Core.Remote.SnapshotStatus;

namespace Custos.Linux.Tests;

/// <summary>Disposable socket-only databases. The helper is independent of the installed agent or its credentials.</summary>
[Collection(HelperLabGroup.Name)]
public sealed class HelperDatabaseLabTests
{
    private const string Source = "Запасы 1С";
    private const string Neighbour = "Соседняя 1С";
    private const string Target = "Проверка helper 1С";
    private const string Marker = "Склад №7";
    private const string Hidden = "unselected-row-8294";
    private static readonly byte[] Pin = SHA256.HashData("approved-test-grant"u8);

    [Fact]
    public async Task Dump_is_bound_to_the_selected_name_and_committed_only_after_rechecking_the_grant()
    {
        string engine = Environment.GetEnvironmentVariable("CUSTOS_WORKSPACE_DATABASE_LAB") ?? "";
        Assert.SkipUnless(engine is DbEngines.PostgreSql or DbEngines.MariaDb or DbEngines.MySql, "Only in the disposable database lab.");
        Assert.True(TestPlace.IsRoot && !TestPlace.Installed && File.Exists("/.dockerenv"));
        Assert.True(File.Exists("/run/custos-workspace-database-lab"));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var token = limit.Token;
        bool postgres = engine == DbEngines.PostgreSql;
        string admin = postgres ? "postgres" : "mysql";
        string quoted = postgres ? "\"" : "`";
        Task<string> Query(string database, string sql) => WorkspaceDatabaseLabTests.SqlAsync(engine, database, Encoding.UTF8.GetBytes(sql), token);
        Task<string> Create(string name) => Query(admin, $"CREATE DATABASE {quoted}{name}{quoted};");
        Task<string> Drop(string name) => Query(admin, $"DROP DATABASE {quoted}{name}{quoted};");
        if (!postgres)
        {
            // Resolve the database and socket with the production helper, never with the
            // credentials in wp-config.php. A second real schema is not part of this grant.
            string root = TestPlace.NewFolder("helper-wp");
            Directory.CreateDirectory(root + "/wp-content/uploads");
            const string allowed = "custos_wp_granted";
            const string denied = "custos_wp_other";
            await Create(allowed);
            await Create(denied);
            var selection = new Scope([root], [], engine, 3306, [allowed]);
            var permission = new Policy("/tmp", root, "ext4", "test-origin", 16, 45)
            {
                Scope = selection, DatabaseIds = Databases.Resolve(selection, token),
            };
            foreach (string database in new[] { allowed, denied })
            {
                File.WriteAllText(root + "/wp-config.php", $"""
                    <?php
                    define('DB_HOST', 'localhost:/run/mysqld/mysqld.sock');
                    define('DB_NAME', '{database}');
                    define('DB_PASSWORD', 'intentionally-wrong');
                    """);
                var row = Assert.Single(Inspection.Inspect(permission,
                    () => Databases.VerifiedMySqlSocket(permission, token), token));
                Assert.Equal(database == allowed ? "matched" : "unapproved", row.State);
                Assert.Equal(database == allowed ? 0 : -1, row.DatabaseIndex);
            }
            await Drop(denied);
            await Drop(allowed);
        }
        await Create(Source);
        await Create(Neighbour);
        string text = postgres ? "text" : "longtext";
        await Query(Source, $"CREATE TABLE inventory (id integer PRIMARY KEY, label {text}); INSERT INTO inventory VALUES (7, '{Marker}'), (8, REPEAT('Z',250000));");
        await Query(Neighbour, $"CREATE TABLE inventory (id integer PRIMARY KEY, label {text}); INSERT INTO inventory VALUES (7, '{Hidden}');");

        var scope = new Scope(["/srv/data"], [], engine, postgres ? 5432 : 3306, [Source]);
        string id = Assert.Single(Databases.Resolve(scope, token));
        Assert.True(SnapshotWire.ValidId(id));
        var policy = new Policy("/srv", "/srv/data", "ext4", "test-origin", 16, 45) { Scope = scope, DatabaseIds = [id] };
        Databases.Verify(policy, token);
        byte[] pin = SnapshotWire.DatabasePin(Pin, id);

        var both = scope with { Databases = [Source, Neighbour] };
        string[] ids = Databases.Resolve(both, token);
        Assert.Equal(id, ids[0]);
        Assert.NotEqual(id, ids[1]);
        using var wire = new MemoryStream();
        void Send(ReadOnlySpan<byte> bytes, CancellationToken _) => wire.Write(bytes);
        var rejected = await Assert.ThrowsAsync<IOException>(() =>
            Databases.ExportAsync(policy, SnapshotWire.DatabasePin(Pin, ids[1]), ids[1], Send, token));
        Assert.Equal(Status.Refused, rejected.Data[typeof(Status)]);
        Assert.Equal(0, wire.Length);

        await Databases.ExportAsync(policy, pin, id, Send, token);
        byte[] sql = Read(wire.ToArray(), pin, committed: true);
        string body = Encoding.UTF8.GetString(sql);
        Assert.Contains(Marker, body, StringComparison.Ordinal);
        Assert.DoesNotContain(Hidden, body, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE ROLE", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CREATE USER", body, StringComparison.OrdinalIgnoreCase);
        await Create(Target);
        await WorkspaceDatabaseLabTests.SqlAsync(engine, Target, sql, token);
        Assert.Equal(Marker, await Query(Target, "SELECT label FROM inventory WHERE id = 7;"));
        Assert.Equal("250000", await Query(Target, "SELECT LENGTH(label) FROM inventory WHERE id = 8;"));
        Assert.Equal(Hidden, await Query(Neighbour, "SELECT label FROM inventory WHERE id = 7;"));

        wire.SetLength(0);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Databases.ExportAsync(policy, pin, id, (bytes, _) =>
            {
                wire.Write(bytes);
                if (wire.Length > SnapshotWire.DatabaseMagic.Length + pin.Length + sizeof(int))
                {
                    stop.Cancel();
                }
            }, stop.Token));
        }
        Assert.NotEmpty(Read(wire.ToArray(), pin, committed: false));

        wire.SetLength(0);
        var broken = await Assert.ThrowsAsync<IOException>(() => Databases.ExportAsync(policy, pin, id, (bytes, _) =>
        {
            if (wire.Length > SnapshotWire.DatabaseMagic.Length + pin.Length + sizeof(int))
            {
                throw new IOException("Test receiver disconnected.");
            }
            wire.Write(bytes);
        }, token));
        Assert.Equal(Status.TransferFailed, broken.Data[typeof(Status)]);
        Assert.NotEmpty(Read(wire.ToArray(), pin, committed: false));

        // The extra grant disappears after streaming has started. Even a successful utility exit
        // is not sufficient to commit these bytes. Only the test's own disposable schema is dropped.
        wire.SetLength(0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var changed = policy with { Scope = both, DatabaseIds = ids };
        var export = Task.Run(() => Databases.ExportAsync(changed, pin, id, (bytes, ct) =>
        {
            wire.Write(bytes);
            if (wire.Length > SnapshotWire.DatabaseMagic.Length + pin.Length + sizeof(int) && started.TrySetResult())
            {
                resume.Wait(ct);
            }
        }, token), token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            await Drop(Neighbour);
        }
        finally
        {
            resume.Set();
        }
        var stale = await Assert.ThrowsAsync<IOException>(() => export);
        Assert.Equal(Status.SourceChanged, stale.Data[typeof(Status)]);
        Assert.NotEmpty(Read(wire.ToArray(), pin, committed: false));
        Databases.Verify(policy, token);

        await Drop(Source);
        if (postgres)
        {
            // Same name, same cluster, different OID.
            await Create(Source);
            Assert.NotEqual(id, Assert.Single(Databases.Resolve(scope, token)));
        }
        wire.SetLength(0);
        Assert.Throws<IOException>(() => Databases.Verify(policy, token));
        await Assert.ThrowsAsync<IOException>(() => Databases.ExportAsync(policy, pin, id, Send, token));
        Assert.Equal(0, wire.Length);
    }

    internal static byte[] Read(ReadOnlySpan<byte> wire, byte[] pin, bool committed)
    {
        Assert.True(wire.StartsWith(SnapshotWire.DatabaseMagic));
        wire = wire[SnapshotWire.DatabaseMagic.Length..];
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
