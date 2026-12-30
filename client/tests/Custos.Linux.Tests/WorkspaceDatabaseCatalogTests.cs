using System.Net.Sockets;
using System.Text;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

// The fixture writes executable scripts and runs them immediately. Keep unrelated process
// launches out of the interval between creating the file and executing it.
[Collection(DatabasePathCheckGroup.Name)]
public sealed class WorkspaceDatabaseCatalogTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Name = "Учёт офиса";
    private const string Version = "17.12 (Debian)";
    private static string Hex(string text) => Convert.ToHexString(Encoding.UTF8.GetBytes(text));

    [Theory]
    [InlineData("100755", true)]
    [InlineData("100750", true)]
    [InlineData("100735", false)]
    [InlineData("100777", false)]
    [InlineData("100757", false)]
    [InlineData("100644", false)]
    [InlineData("120755", false)]
    public void Trusted_tools_need_a_regular_executable_without_group_or_world_write(string octal, bool accepted) =>
        Assert.Equal(accepted, DbFinder.WorkspaceToolMode(Convert.ToUInt32(octal, 8)));

    [Theory]
    [InlineData(".s.PGSQL.5432", 5432)]
    [InlineData(".s.PGSQL.65535", 65535)]
    [InlineData(".s.PGSQL.5432.lock", null)]
    [InlineData(".s.PGSQL.05432", null)]
    [InlineData(".s.PGSQL.-2", null)]
    [InlineData(".s.PGSQL.65536", null)]
    [InlineData(".s.PGSQL.0", null)]
    public void Only_canonical_Postgres_socket_names(string value, int? port) =>
        Assert.Equal(port, DbFinder.PostgresSocketPort(value));

    [Fact]
    public void Local_inventory_uses_exact_names_and_a_required_cluster_identity()
    {
        string header = $"v\t{Hex(Version)}\t5432\t1376548123\n";
        string database = $"d\t{Hex(Name)}\t16385\n";
        var snapshot = ProcessDbClient.ReadSocketInventory(header + database, true, 5432);
        Assert.Equal(Name, Assert.Single(snapshot.Server.Databases));
        Assert.Equal("16385", snapshot.Identities[Name]);
        Assert.Equal("1376548123", snapshot.Cluster);
        Assert.Equal("17.12", WorkspaceDatabaseCatalog.NumericVersion(snapshot.Server.Version));
        Assert.False(snapshot.TooMany);
        foreach (var malformed in new[]
        {
            header + database + database, header + database + $"d\t{Hex("other")}\t16385\n",
            header + $"d\t{Hex(Name)}", header + "d\tff\t1000",
            header + $"d\t{Hex(Name)}\t0", $"v\t{Hex(Version)}\t5432\t0\n", "",
        })
        {
            Assert.Throws<DbException>(() => ProcessDbClient.ReadSocketInventory(malformed, true, 5432));
        }
        Assert.Throws<DbException>(() => ProcessDbClient.ReadSocketInventory(header, true, 5433));
        string all = string.Concat(Enumerable.Range(1, 129).Select(i => $"d\t{Hex("base" + i)}\t{i}\n"));
        Assert.True(ProcessDbClient.ReadSocketInventory(header + all, true, 5432).TooMany);
    }

    [Fact]
    public void MySql_inventory_accepts_socket_only_port_zero_but_not_a_different_port()
    {
        const string maria = "5.5.5-10.11.3-MariaDB-1";
        string header = $"v\t{Hex(maria)}\t0\t1\t0\t{Hex("/var/lib/mysql/")}\n";
        var record = ProcessDbClient.ReadSocketInventory(header + $"d\t{Hex(Name)}\n", false, 3306);
        Assert.Equal(Name, Assert.Single(record.Server.Databases));
        Assert.True(record.Server.CaseSensitiveNames);
        Assert.Equal("10.11.3", WorkspaceDatabaseCatalog.NumericVersion(record.Server.Version));
        Assert.Equal("?", WorkspaceDatabaseCatalog.NumericVersion("see /private/file"));
        Assert.Throws<DbException>(() => ProcessDbClient.ReadSocketInventory(
            header.Replace("\t0\t1\t", "\t3317\t1\t", StringComparison.Ordinal), false, 3306));
    }

    [Theory]
    [InlineData(DbEngines.MySql, "mysql", "mysqldump")]
    [InlineData(DbEngines.MariaDb, "mariadb", "mariadb-dump")]
    public void MySql_clients_use_explicit_socket_only_without_defaults_or_globals(string engine, string query, string dump)
    {
        using var pg = new Fixture();
        const string handshake = """
            test "$1" = --no-defaults
            test "$2" = --skip-password
            test "$3" = --protocol=SOCKET
            test "$4" = --host=localhost
            test "$5" = --socket=/run/mysqld/mysqld.sock
            test "$MYSQL_TEST_LOGIN_FILE" = /dev/null/custos
            """;
        pg.Script(query, handshake + $"\nprintf 'v\\t{Hex("8.4.0")}\\t3306\\t1\\t0\\t{Hex("/var/lib/mysql/")}\\nd\\t{Hex(Name)}\\n'");
        pg.Script(dump, handshake + "\necho diagnostic >&2\necho '-- Dump completed'");
        var server = new TaskDatabaseServer { Engine = engine, BinDir = pg.Folder, Host = "localhost", Port = 3306 };
        var client = new ProcessDbClient(server, null, local: new DbLocalAccess("/run/mysqld/mysqld.sock") { SocketOnly = true });
        Assert.Equal(Name, Assert.Single(client.InspectSocket(Token).Server.Databases));
        Assert.Throws<DbException>(() => client.StartDump(null, "8.4.0", Token));
        using var queryDump = client.StartDump(Name, "8.4.0", Token);
        queryDump.Output.CopyTo(Stream.Null);
        Assert.Equal(new DbDumpExit(0, ""), queryDump.WaitForExit());
    }

    [Fact]
    public void Missing_tools_explain_a_disabled_candidate_and_never_grant_a_run()
    {
        var endpoint = new WorkspaceDatabaseEndpoint(DbEngines.PostgreSql, "/run/postgresql/.s.PGSQL.5432", 5432, 1, null);
        var catalog = new WorkspaceDatabaseCatalog(_ => [endpoint]);
        var row = Assert.Single(catalog.Discover(Token));
        Assert.False(row.Ready);
        Assert.Equal("tools_missing", row.Code);
        Assert.Equal(row.Code, Assert.Throws<WorkspaceDatabaseException>(() => catalog.Inspect(row.Id, Token)).Code);
    }

    [Fact]
    public void Inspect_trial_and_run_are_bound_to_the_socket_and_never_request_global_roles()
    {
        using var pg = new Fixture();
        var catalog = pg.Catalog;
        var instance = Assert.Single(catalog.Discover(Token));
        Assert.True(instance.Ready);
        Assert.Null(instance.Code);
        Assert.Equal("17.12", instance.Version);
        Assert.True(WorkspaceDatabasePolicy.IsInstanceId(instance.Id));
        var selection = catalog.Inspect(instance.Id, Token);
        Assert.Equal(instance, selection.Instance);
        Assert.Equal(Name, Assert.Single(selection.Databases));
        var server = selection.Server;
        Assert.False(server.AllDatabases);
        Assert.Null(server.CredentialId);
        server.Include = [Name];
        catalog.Trial(server, Token);
        var client = catalog.CreateBoundClient(server);
        Assert.Equal(Name, Assert.Single(client.Inspect(Token).Databases));
        Assert.Throws<DbException>(() => client.StartDump(null, instance.Version, Token));
        Assert.Throws<DbException>(() => client.StartDump("other", instance.Version, Token));
        using var dump = client.StartDump(Name, instance.Version, Token);
        dump.Output.CopyTo(Stream.Null);
        Assert.Equal(new DbDumpExit(0, ""), dump.WaitForExit());

        pg.Inventory("24680", "17000");
        Assert.Throws<DbException>(() => client.StartDump(Name, instance.Version, Token));
        var replacement = catalog.Inspect(instance.Id, Token);
        Assert.NotEqual(selection.Identities[Name], replacement.Identities[Name]);
        pg.Inventory("13579", "17000");
        Assert.NotEqual(instance.Id, Assert.Single(catalog.Discover(Token)).Id);
        Assert.Equal("stale_source", Assert.Throws<WorkspaceDatabaseException>(() => catalog.Trial(server, Token)).Code);
    }

    [Fact]
    public void No_fallback_to_a_saved_program_host_account_or_unspecified_selection()
    {
        using var pg = new Fixture();
        var catalog = pg.Catalog;
        var instance = Assert.Single(catalog.Discover(Token));
        Assert.True(instance.Ready, instance.Code);
        var server = catalog.Inspect(instance.Id, Token).Server;
        Assert.Throws<WorkspaceDatabaseException>(() => catalog.Trial(server, Token));
        server.Include = [Name];
        server.Host = "other.example";
        Assert.Throws<WorkspaceDatabaseException>(() => catalog.Trial(server, Token));
        server.Host = "localhost";
        server.CredentialId = "other";
        Assert.Throws<WorkspaceDatabaseException>(() => catalog.Trial(server, Token));
        server.CredentialId = null;
        server.BinDir = "/not/the/discovered/tools";
        Assert.Equal("stale_source", Assert.Throws<WorkspaceDatabaseException>(() => catalog.Trial(server, Token)).Code);
        Assert.Throws<DbException>(() => new ProcessDbClient(server, null).Inspect(Token));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => catalog.Discover(stop.Token));
    }

    [Fact]
    public void Trial_refuses_a_truncated_dump_or_nonzero_exit_without_returning_tool_text()
    {
        using var pg = new Fixture();
        var catalog = pg.Catalog;
        var instance = Assert.Single(catalog.Discover(Token));
        Assert.True(instance.Ready, instance.Code);
        var server = catalog.Inspect(instance.Id, Token).Server;
        server.Include = [Name];
        // A failure to launch the tool can have the same public code as a failed export.
        foreach (var (marker, script) in new[] { ("truncated", "echo truncated"), ("failed", "echo sensitive >&2; exit 3") })
        {
            pg.Script("pg_dump", $": > {marker}\n{script}");
            var failure = Assert.Throws<WorkspaceDatabaseException>(() => catalog.Trial(server, Token));
            Assert.True(File.Exists(Path.Combine(pg.Folder, marker)), $"pg_dump did not reach the {marker} case.");
            Assert.Equal("export_failed", failure.Code);
            Assert.Equal(failure.Code, failure.Message);
            Assert.Null(failure.InnerException);
        }
        pg.Script("psql", ": > rejected\necho sensitive >&2; exit 3");
        var rejected = Assert.Single(catalog.Discover(Token));
        Assert.True(File.Exists(Path.Combine(pg.Folder, "rejected")));
        Assert.False(rejected.Ready);
        Assert.Equal("access_denied", rejected.Code);
        Assert.Equal("access_denied", Assert.Throws<WorkspaceDatabaseException>(() => catalog.Inspect(rejected.Id, Token)).Code);
    }

    // Only the test can pass a non-system socket. The production finder has no environment overrides.
    [Fact]
    public void Disposable_local_socket_exports_the_selected_database()
    {
        string? socket = Environment.GetEnvironmentVariable("CUSTOS_TEST_CATALOG_SOCKET");
        Assert.SkipUnless(!Native.IsRoot && socket is not null, "Needs a temporary user-owned DB fixture.");
        string engine = Environment.GetEnvironmentVariable("CUSTOS_TEST_CATALOG_ENGINE")!;
        string folder = Environment.GetEnvironmentVariable("CUSTOS_TEST_CATALOG_BIN")!;
        var endpoint = new WorkspaceDatabaseEndpoint(engine, socket, DbEngines.DefaultPort(engine), Native.geteuid(), folder);
        var catalog = new WorkspaceDatabaseCatalog(_ => [endpoint]);
        var instance = Assert.Single(catalog.Discover(Token));
        var selected = catalog.Inspect(instance.Id, Token);
        Assert.True(instance.Ready);
        Assert.Equal(engine, instance.Engine);
        Assert.Contains(Name, selected.Databases);
        selected.Server.Include = [Name];
        catalog.Trial(selected.Server, Token);
        var client = catalog.CreateBoundClient(selected.Server);
        var info = client.Inspect(Token);
        using var stream = new DumpStream(client.StartDump(Name, info.Version, Token), engine);
        stream.CopyTo(Stream.Null);
        Assert.True(stream.Bytes > 0);
        Assert.Null(stream.Error);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _folder = TestPlace.NewFolder("ws-pg");
        internal string Folder => _folder;
        private readonly Socket _socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        internal WorkspaceDatabaseCatalog Catalog { get; }

        internal Fixture()
        {
            string path = Path.Combine(_folder, ".s.PGSQL.5432");
            _socket.Bind(new UnixDomainSocketEndPoint(path));
            var endpoint = new WorkspaceDatabaseEndpoint(DbEngines.PostgreSql, path, 5432, Native.geteuid(), _folder);
            Catalog = new WorkspaceDatabaseCatalog(_ => [endpoint]);
            Inventory("24680", "16385");
            Script("pg_dump", $"""
                test "$1" = --no-password
                test "$2" = "--host={_folder}"
                test "$3" = --port=5432
                test "$4" = --no-owner
                test "$5" = --no-acl
                test "$6" = "{Name}"
                echo '-- PostgreSQL database dump complete'
                """);
        }

        internal void Inventory(string cluster, string oid) => Script("psql",
            $"printf 'v\\t{Hex(Version)}\\t5432\\t{cluster}\\nd\\t{Hex(Name)}\\t{oid}\\n'");

        internal void Script(string name, string body)
        {
            string path = Path.Combine(_folder, name);
            File.WriteAllText(path, "#!/bin/sh\nset -eu\ntest \"$PGPASSFILE\" = /dev/null/custos\n"
                + "test \"$HOME\" = /dev/null\ntest -z \"${PGHOSTADDR-}${PGPASSWORD-}${PGSERVICE-}${MYSQL_PWD-}\"\n" + body + "\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => _socket.Dispose();
    }
}
