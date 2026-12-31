using System.Text;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Linux.Tests;

// A concurrent fork can inherit the fixture's write descriptor and make its first exec fail with ETXTBSY.
[Collection("Application planner")]
public sealed class NextcloudDatabaseTests
{
    private const string Data = "/srv/Данные cloud";
    private static readonly string Expected = Convert.ToHexString(Encoding.UTF8.GetBytes("local::" + Data + "/"));
    private static readonly DbAccount Reader = new("saved-reader", "fixture-password");

    [Theory]
    [InlineData(DbEngines.MySql)]
    [InlineData(DbEngines.MariaDb)]
    [InlineData(DbEngines.PostgreSql)]
    public void Only_the_saved_connection_is_used_and_paths_are_compared_locally(string engine)
    {
        var source = Source(engine);
        var client = new ProcessDbClient(source, Reader);
        Assert.True(client.CheckNextcloudStorage(Data + "/", "32.0.5", TestContext.Current.CancellationToken));
        string args = File.ReadAllText(Path.Combine(source.BinDir, "args"));
        Assert.Contains("--host=127.0.0.1\n--port=25431\n", args, StringComparison.Ordinal);
        Assert.DoesNotContain(Reader.Password!, args, StringComparison.Ordinal);
        Assert.DoesNotContain(Data, args, StringComparison.Ordinal);
        Assert.DoesNotContain(Expected, args, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("READ ONLY;", args, StringComparison.Ordinal);
        Assert.Contains("oc_storages", args, StringComparison.Ordinal);
        Assert.Contains("oc_share_external", args, StringComparison.Ordinal);
        Assert.Contains("encryption_enabled", args, StringComparison.Ordinal);
        Assert.Contains("f.encrypted", args, StringComparison.Ordinal);
        if (engine == DbEngines.PostgreSql)
        {
            Assert.Contains("--username=saved-reader\n--dbname=team-cloud_2\n-X\n", args, StringComparison.Ordinal);
            Assert.Contains("ON_ERROR_STOP=1", args, StringComparison.Ordinal);
        }
        else
        {
            Assert.StartsWith("--no-defaults\n--protocol=TCP\n", args, StringComparison.Ordinal);
            Assert.Contains("--user=saved-reader\n", args, StringComparison.Ordinal);
            Assert.Contains("--database=team-cloud_2\n", args, StringComparison.Ordinal);
        }

        Assert.False(client.CheckNextcloudStorage(Data + "2", "32.0.5", TestContext.Current.CancellationToken));
        Assert.Equal(args + args, File.ReadAllText(Path.Combine(source.BinDir, "args")));
    }

    [Theory]
    [InlineData(DbEngines.MariaDb, "32.0.5", "33000Date20251209123503")]
    [InlineData(DbEngines.PostgreSql, "32.0.5", "33000Date20251209123503")]
    [InlineData(DbEngines.MariaDb, "32.0.15", "34000Date20260318095645")]
    [InlineData(DbEngines.PostgreSql, "32.0.15", "34000Date20260318095645")]
    public void Storage_must_match_the_release_migration(string engine, string release, string latest)
    {
        var source = Source(engine, migration: latest);
        var client = new ProcessDbClient(source, Reader);
        var token = TestContext.Current.CancellationToken;
        Assert.True(client.CheckNextcloudStorage(Data, release, token));
        string other = release == "32.0.5" ? "32.0.15" : "32.0.5";
        Assert.False(client.CheckNextcloudStorage(Data, other, token));
    }

    [Theory]
    [InlineData("schema-error")]
    [InlineData("schema-empty")]
    [InlineData("storage-error")]
    [InlineData("storage-empty")]
    [InlineData("storage-duplicate")]
    public void Only_one_confirmed_storage_row_and_clean_exit_can_pass(string mode)
    {
        var source = Source(DbEngines.MariaDb, mode);
        Assert.False(new ProcessDbClient(source, Reader).CheckNextcloudStorage(Data, "32.0.5", TestContext.Current.CancellationToken));
        string args = File.ReadAllText(Path.Combine(source.BinDir, "args"));
        Assert.Equal(!mode.StartsWith("schema", StringComparison.Ordinal), args.Contains("FROM oc_storages", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(DbEngines.MySql)]
    [InlineData(DbEngines.PostgreSql)]
    public void Invalid_scope_or_transport_never_starts_the_tool(string engine)
    {
        var source = Source(engine);
        var client = new ProcessDbClient(source, Reader);
        var token = TestContext.Current.CancellationToken;
        Assert.Throws<OperationCanceledException>(() => client.CheckNextcloudStorage(Data, "32.0.5", new CancellationToken(true)));
        Assert.False(client.CheckNextcloudStorage(Data, "32.0.6", token));
        Assert.False(new ProcessDbClient(source, null).CheckNextcloudStorage(Data, "32.0.5", token));
        Assert.False(new ProcessDbClient(source, Reader, local: new("/tmp/socket")).CheckNextcloudStorage(Data, "32.0.5", token));
        foreach (string path in new[] { "", "/", "/a/../b", "/data//b", "relative", "/path\n" })
        {
            Assert.False(client.CheckNextcloudStorage(path, "32.0.5", token));
        }

        source.AllDatabases = true;
        Assert.False(client.CheckNextcloudStorage(Data, "32.0.5", token));
        source.AllDatabases = false;
        source.Exclude = ["other"];
        Assert.False(client.CheckNextcloudStorage(Data, "32.0.5", token));
        source.Exclude = [];
        source.Include = ["a", "b"];
        Assert.False(client.CheckNextcloudStorage(Data, "32.0.5", token));
        source.Include = [];
        Assert.False(client.CheckNextcloudStorage(Data, "32.0.5", token));
        foreach (string name in new[] { "", "--help", "-X", "dbname=wrong", "host=other", "postgresql://other/db", "a'b",
                     "a\nb", "db; SELECT 1", new string('a', 65), engine == DbEngines.PostgreSql ? "postgres" : "mysql" })
        {
            source.Include = [name];
            Assert.False(client.CheckNextcloudStorage(Data, "32.0.5", token));
        }
        source.Include = ["team-cloud_2"];
        source.Host = "localhost";
        Assert.False(client.CheckNextcloudStorage(Data, "32.0.5", token));
        source.Host = "127.0.0.1";
        source.CredentialId = null;
        Assert.False(client.CheckNextcloudStorage(Data, "32.0.5", token));
        Assert.False(File.Exists(Path.Combine(source.BinDir, "args")));
    }

    private static TaskDatabaseServer Source(string engine, string mode = "pass", string migration = "33000Date20251209123503")
    {
        string bin = TestPlace.NewFolder("cloud-probe");
        string path = Path.Combine(bin, engine switch
        {
            DbEngines.PostgreSql => "psql",
            DbEngines.MariaDb => "mariadb",
            _ => "mysql",
        });
        File.WriteAllText(path, $$"""
            #!/bin/sh
            set -e
            printf '%s\n' "$@" >> args
            case "$0" in
              *psql) test "$PGPASSWORD" = fixture-password && test -z "$MYSQL_PWD" || exit 1 ;;
              *) test "$MYSQL_PWD" = fixture-password && test -z "$PGPASSWORD" || exit 1 ;;
            esac
            for arg do statement=$arg; done
            case "$statement" in
              *information_schema.tables*) phase=schema; record=1 ;;
              *"FROM oc_storages"*"MAX(version) FROM oc_migrations WHERE app = 'core') = '{{migration}}';"*)
                phase=storage; record={{Expected}} ;;
              *"FROM oc_storages"*) exit 0 ;;
              *) exit 1 ;;
            esac
            test "{{mode}}" != "$phase-empty" || exit 0
            echo "$record"
            if test "{{mode}}" = "$phase-error"; then echo diagnostic-only >&2; exit 1; fi
            if test "{{mode}}" = "$phase-duplicate"; then echo "$record"; fi
            """);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return new TaskDatabaseServer
        {
            Engine = engine, BinDir = bin, Host = "127.0.0.1", Port = 25431,
            CredentialId = "saved-id", AllDatabases = false, Include = ["team-cloud_2"],
        };
    }
}
