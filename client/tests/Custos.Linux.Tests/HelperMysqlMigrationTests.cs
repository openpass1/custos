using System.Security.Cryptography;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

/// <summary>The disposable OpenSSH and LVM job provides a private database server and socket.</summary>
[Collection(HelperLabGroup.Name)]
public sealed class HelperMysqlMigrationTests
{
    private const string Lab = "/run/custos-migration";

    [Fact]
    public async Task Bash_and_Helper_2_restore_both_dates_and_only_the_reviewed_application_grants()
    {
        string engine = Environment.GetEnvironmentVariable("CUSTOS_HELPER_SSH_MYSQL_LAB") ?? "";
        Assert.SkipUnless(engine is DbEngines.MySql or DbEngines.MariaDb, "Needs the disposable MySQL or MariaDB SSH lab.");
        string? helper = Environment.GetEnvironmentVariable("CUSTOS_HELPER_LAB");
        Assert.NotNull(helper);
        Assert.True(Path.IsPathFullyQualified(helper) && File.Exists(helper));
        Assert.True(Disks.CanLvm && !TestPlace.Installed);
        Assert.True(Native.Stat(Lab) is { Uid: 0, Mode: 0x41c0 }); // directory, 0700
        var table = MountTable.Read();
        foreach (string path in new[] { Lab, "/run/mysqld", "/var/lib/mysql", "/etc/custos" })
        {
            Assert.Equal("tmpfs", table.At(path)?.FileSystem);
        }
        Assert.NotEqual(Assert.IsType<string>(new FileInfo("/proc/1/ns/mnt").LinkTarget),
            Assert.IsType<string>(new FileInfo("/proc/self/ns/mnt").LinkTarget));
        Assert.DoesNotContain(File.ReadLines("/proc/self/mountinfo"),
            line => line.Contains(" shared:", StringComparison.Ordinal) || line.Contains(" master:", StringComparison.Ordinal));
        var mysql = Assert.IsType<UnixAccount>(Native.Account("mysql"));
        Assert.True(mysql is { Uid: > 0, Gid: > 0 });
        Assert.True(DbFinder.IsSocket("/run/mysqld/mysqld.sock", mysql.Uid));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        await HelperSshLabTests.RunMysqlMigrationAsync(helper, engine, limit.Token);
    }

    internal static void Phase(string phase, CancellationToken token, string? folder = null)
    {
        token.ThrowIfCancellationRequested();
        Disks.Run("/bin/bash", Lab + "/phase.sh", phase, folder ?? "");
    }

    internal static async Task CheckAsync(StoredSet set, bool old, string folder, string engine, CancellationToken token)
    {
        string directory = Path.Combine(folder, "db", engine);
        Assert.Equal(old ? 1 : 0, set.Header.Databases.Count(db => db.IsUsers));
        foreach (var db in set.Header.Databases)
        {
            Assert.True(db.Ok);
            Assert.Equal(engine, db.Engine);
            string file = (db.Name ?? "_users") + ".sql";
            Assert.Equal($"db/{engine}/{file}", db.File);
            byte[] bytes = await File.ReadAllBytesAsync(Path.Combine(directory, file), token);
            Assert.NotEmpty(bytes);
            Assert.Equal(db.Bytes, bytes.LongLength);
            Assert.Equal(db.Sha256, SetManifest.ToHex(SHA256.HashData(bytes)));
            // The synthetic Bash account dump is inspected, never replayed or included in assertion output.
            string sql = Encoding.UTF8.GetString(bytes);
            Assert.False(sql.Contains("before-unselected", StringComparison.Ordinal), "Unexpected sixth database.");
            if (db.IsUsers)
            {
                string[] lines = sql.Replace("`", "", StringComparison.Ordinal)
                    .Replace("'", "", StringComparison.Ordinal).Split('\n');
                Assert.True(old && lines.Any(line => line.Contains("CREATE USER ", StringComparison.OrdinalIgnoreCase)
                    && line.Contains("www-data@localhost ", StringComparison.Ordinal)), "Missing application account.");
                Assert.True(lines.Any(line => line.Contains("GRANT SELECT, INSERT ON site.orders TO www-data@localhost;",
                    StringComparison.OrdinalIgnoreCase)), "Missing application table grant.");
            }
        }
        Phase(old ? "restore-before" : "restore-after", token, directory);
    }
}
