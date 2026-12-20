using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class DatabaseToolCheckTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(DbEngines.MySql, "mysqldump mysql")]
    [InlineData(DbEngines.MySql, "mariadb-dump mariadb")]
    [InlineData(DbEngines.MariaDb, "mariadb-dump mariadb")]
    [InlineData(DbEngines.MariaDb, "mysqldump mysql")]
    [InlineData(DbEngines.PostgreSql, "pg_dump pg_dumpall psql")]
    [InlineData(DbEngines.SqlServer, "sqlcmd")]
    [InlineData(DbEngines.Oracle, "sqlplus")]
    [InlineData(DbEngines.Firebird, "gbak isql-fb")]
    [InlineData(DbEngines.Firebird, "gbak isql")]
    [InlineData(DbEngines.MongoDb, "mongodump mongosh")]
    public void Complete_tools_are_reported_without_invoking_them(string engine, string names)
    {
        string bin = TestPlace.NewFolder("tools");
        foreach (string name in names.Split(' '))
        {
            Program(bin, name);
        }

        Assert.Equal(new DatabaseTools("found", DbTools.NeededTools(engine), bin), DatabaseToolCheck.Inspect(engine, bin, Token));
        Assert.False(File.Exists(Path.Combine(bin, "ran")));
    }

    [Theory]
    [InlineData(DbEngines.PostgreSql, "pg_dump psql", "pg_dumpall")]
    [InlineData(DbEngines.PostgreSql, "pg_dump pg_dumpall", "psql")]
    [InlineData(DbEngines.PostgreSql, "psql pg_dumpall", "pg_dump")]
    [InlineData(DbEngines.Firebird, "gbak", "isql-fb")]
    [InlineData(DbEngines.MongoDb, "mongodump", "mongosh")]
    [InlineData(DbEngines.MySql, "mysql", "mysqldump")]
    public void An_existing_folder_is_never_supplemented_from_another_installation(string engine, string present, string missing)
    {
        string bin = TestPlace.NewFolder("partial");
        Assert.Equal("not_found", DatabaseToolCheck.Inspect(engine, bin, Token).State);
        foreach (string name in present.Split(' '))
        {
            Program(bin, name);
        }

        string other = Directory.CreateDirectory(Path.Combine(bin, "other")).FullName;
        Program(other, missing);
        var partial = DatabaseToolCheck.Inspect(engine, bin, Token);
        Assert.Equal("incomplete", partial.State);
        Assert.Equal(bin, partial.Directory);
        File.CreateSymbolicLink(Path.Combine(bin, missing), "other/" + missing);
        Assert.Equal("found", DatabaseToolCheck.Inspect(engine, bin, Token).State);
        File.SetUnixFileMode(Path.Combine(other, missing), UnixFileMode.UserRead);
        Assert.Equal("not_executable", DatabaseToolCheck.Inspect(engine, bin, Token).State);
    }

    [Fact]
    public void Finder_matches_the_choice_the_real_client_would_make()
    {
        string bin = TestPlace.NewFolder("alternatives");
        Program(bin, "mariadb-dump");
        Program(bin, "mysql");
        Program(bin, "mysqldump");
        File.SetUnixFileMode(Path.Combine(bin, "mariadb-dump"), UnixFileMode.UserRead);
        Assert.Equal("found", DatabaseToolCheck.Inspect(DbEngines.MySql, bin, Token).State);
        Assert.Equal("not_executable", DatabaseToolCheck.Inspect(DbEngines.MariaDb, bin, Token).State);
        string link = Path.Combine(bin, "linked");
        Directory.CreateSymbolicLink(link, ".");
        Assert.Equal("found", DatabaseToolCheck.Inspect(DbEngines.MySql, link, Token).State);
    }

    [Fact]
    public void Only_the_original_SQL_dump_clients_fall_back_for_a_missing_directory()
    {
        string gone = Path.Combine(TestPlace.NewFolder("fallback"), "missing");
        // Compare both lookups against the same namespace. Concurrent mount tests can
        // invalidate one of two independent probes while leaving the other intact.
        var mounts = MountTable.Read();
        foreach (string engine in DbEngines.LocalEngines.Where(DbEngines.IsSqlDump))
        {
            var expected = DatabaseToolCheck.Inspect(engine, null, mounts, Token);
            Assert.NotEqual("unknown", expected.State);
            Assert.Equal(expected, DatabaseToolCheck.Inspect(engine, gone, mounts, Token));
        }

        foreach (string engine in new[] { DbEngines.Oracle, DbEngines.MongoDb, DbEngines.Firebird, DbEngines.SqlServer })
        {
            Assert.Equal("not_found", DatabaseToolCheck.Inspect(engine, gone, mounts, Token).State);
            Assert.Equal("not_found", DatabaseToolCheck.Inspect(engine, "", mounts, Token).State);
        }
    }

    [Theory]
    [InlineData("nfs4")]
    [InlineData("cifs")]
    [InlineData("autofs")]
    [InlineData("fuse.sshfs")]
    public void Network_paths_and_links_to_them_never_trigger_fallback(string type)
    {
        string bin = TestPlace.NewFolder("network");
        string remote = TestPlace.NewFolder("elsewhere");
        Program(remote, "mysql");
        Program(remote, "mysqldump");
        Program(bin, "mysqldump");
        File.CreateSymbolicLink(Path.Combine(bin, "mysql"), Path.Combine(remote, "mysql"));
        var mounts = new MountTable([new(8, 1, "/", "/", "ext4", "/dev/sda1") { MountId = 1 },
            new(0, 7, "/", remote, type, "remote") { MountId = 2 }]);
        foreach (string path in new[] { bin, remote, remote + "/missing" })
        {
            var result = DatabaseToolCheck.Inspect(DbEngines.MySql, path, mounts, Token);
            Assert.Equal("unknown", result.State);
            Assert.Null(result.Directory);
        }
    }

    [Fact]
    public void Embedded_and_unresolved_tools_are_distinct_and_cancellation_is_propagated()
    {
        Assert.Equal(new DatabaseTools("embedded", string.Empty, null), DatabaseToolCheck.Inspect(DbEngines.Sqlite, null, null, Token));
        Assert.Equal("unknown", DatabaseToolCheck.Inspect("unrecognized", null, Token).State);
        Assert.Equal("unknown", DatabaseToolCheck.Inspect(DbEngines.MySql, "/usr/bin", null, Token).State);
        foreach (string path in new[] { "relative", "//remote/tools", "/proc/self", "/var/../usr", "/bad\nname" })
        {
            Assert.Equal("unknown", DatabaseToolCheck.Inspect(DbEngines.MySql, path, Token).State);
        }

        string bin = TestPlace.NewFolder("cycle");
        File.CreateSymbolicLink(Path.Combine(bin, "sqlcmd"), "sqlcmd");
        Assert.Equal("unknown", DatabaseToolCheck.Inspect(DbEngines.SqlServer, bin, Token).State);
        Assert.Throws<OperationCanceledException>(() => DatabaseToolCheck.Inspect(DbEngines.Sqlite, null, new CancellationToken(canceled: true)));
    }

    private static void Program(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, $"#!/bin/sh\ntouch '{folder}/ran'\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }
}
