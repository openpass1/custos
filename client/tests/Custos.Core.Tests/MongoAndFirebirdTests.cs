#if !CUSTOS_LEGACY
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class MongoAndFirebirdTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("mongodb://other/")]
    [InlineData("foo,bar")]
    [InlineData("host/1234:alias")]
    [InlineData("host\n--version")]
    public void A_host_cannot_override_the_selected_endpoint(string host)
    {
        var token = TestContext.Current.CancellationToken;
        var mongo = new MongoDbClient(new TaskDatabaseServer { Engine = DbEngines.MongoDb, Host = host }, null);
        var firebird = new FirebirdClient(new TaskDatabaseServer { Engine = DbEngines.Firebird, Host = host }, null);
        Assert.Equal(Messages.DbNativeBadHost, Assert.Throws<DbException>(() => mongo.Inspect(token)).Message);
        Assert.Equal(Messages.DbNativeBadHost, Assert.Throws<DbException>(() => firebird.Inspect(token)).Message);
    }

    [Theory]
    [InlineData("other:db")]
    [InlineData(@"\\host\share\x.fdb")]
    [InlineData("dir/file.fdb")]
    [InlineData("/data/../x.fdb")]
    [InlineData("test\r\nquit;")]
    [InlineData("")]
    public void Firebird_only_accepts_a_server_path_or_alias(string path)
    {
        var client = Firebird(path);
        var error = Assert.Throws<DbException>(() => client.Inspect(TestContext.Current.CancellationToken));
        Assert.Equal(Messages.DbFirebirdSource, error.Message);
    }

    [Theory]
    [InlineData(@"C:\1С\test data.fdb", "test data.fdb")]
    [InlineData("/db/store.fdb", "store.fdb")]
    [InlineData("shop", "shop")]
    public void Firebird_probes_the_exact_database_and_gbak_uses_the_same_address(string path, string name)
    {
        StubDbTool.Write(_temp, "isql-fb", """
            test "$ISC_USER" = "operator"
            test "$ISC_PASSWORD" = "test-secret"
            grep -q ENGINE_VERSION input
            printf '\n4.0.5                \r\n'
            """);
        StubDbTool.Write(_temp, "gbak", """
            test "$ISC_USER" = "operator"
            test "$ISC_PASSWORD" = "test-secret"
            test "$#" -eq 3
            printf '\000\002\004\013\000\000\000\004' > "$3"
            """);
        var client = Firebird(path);
        var token = TestContext.Current.CancellationToken;
        var info = client.Inspect(token);
        Assert.Equal(name, Assert.Single(info.Databases));
        Assert.Equal("4.0.5", info.Version);
        string endpoint = "127.0.0.1/3111:" + path;
        Assert.Equal("-q -b " + endpoint, Args);
        Assert.Throws<DbException>(() => client.StartDump("another-db", info.Version, token));
        using var dump = client.StartDump(name, info.Version, token);
        Assert.StartsWith("-b " + endpoint + " ", Args, StringComparison.Ordinal);
        Assert.DoesNotContain("test-secret", Args, StringComparison.Ordinal);
        dump.Output.CopyTo(Stream.Null);
        Assert.Equal(0, dump.WaitForExit().Code);
    }

    [Fact]
    public void Firebird_refuses_gbak_text_in_place_of_a_backup()
    {
        StubDbTool.Write(_temp, "gbak", """echo 'missing source' > "$3" """);
        var error = Assert.Throws<DbException>(() => Firebird("shop").StartDump("shop", "4", TestContext.Current.CancellationToken));
        Assert.Equal(Messages.DbFirebirdBackupInvalid, error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("foo/bar")]
    [InlineData("admin")]
    [InlineData("local")]
    [InlineData("config")]
    public void Mongo_never_starts_an_unscoped_or_system_dump(string? name)
    {
        var error = Assert.Throws<DbException>(() => Mongo().StartDump(name, "8", TestContext.Current.CancellationToken));
        Assert.Equal(Messages.DbMongoInvalidName, error.Message);
    }

    [Fact]
    public void Mongo_authenticates_without_secrets_in_arguments_and_requires_a_complete_inventory_for_all()
    {
        StubDbTool.Write(_temp, "mongosh", """
            test "$CUSTOS_MONGO_USER" = "operator"
            test "$CUSTOS_MONGO_PASSWORD" = "test-secret"
            echo '{"version":"8.0.1","names":["shop","данные"]}'
            """);
        StubDbTool.Write(_temp, "mongodump", "exit 1");
        var token = TestContext.Current.CancellationToken;
        var info = Mongo("test-secret").Inspect(token);
        Assert.Equal("8.0.1", info.Version);
        Assert.Equal(["shop", "данные"], info.Databases);
        Assert.Contains("--port=27017", Args, StringComparison.Ordinal);
        Assert.Contains("authorizedDatabases:false", Args, StringComparison.Ordinal);
        Assert.DoesNotContain("test-secret", Args, StringComparison.Ordinal);
        Assert.Empty(File.ReadAllText(_temp.Combine("input")));
        Mongo("test-secret", all: false).Inspect(token);
        Assert.Contains("authorizedDatabases:true", Args, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mongo_removes_the_private_password_file_on_success_and_failure(bool fail)
    {
        StubDbTool.Write(_temp, "mongodump", """
            for arg in "$@"; do
                case "$arg" in
                    --config=*) config=$(printf '%s' "$arg" | cut -d= -f2-) ;;
                    --archive=*) path=$(printf '%s' "$arg" | cut -d= -f2-) ;;
                esac
            done
            printf '%s' "$config" > config-path
            test "$(wc -l < "$config")" -eq 1
            grep -q '^password: "test-secret' "$config"
            printf '\155\342\231\201\005\000\000\000\000\005\000\000\000\000\377\377\377\377' > "$path"
            """ + (fail ? "\ncat \"$config\" >&2; exit 1" : ""));
        var client = Mongo("test-secret\"\nuri: invalid");
        var token = TestContext.Current.CancellationToken;
        if (fail)
        {
            var error = Assert.Throws<DbException>(() => client.StartDump("shop", "8", token));
            Assert.DoesNotContain("test-secret", error.ToString(), StringComparison.Ordinal);
        }
        else
        {
            using var dump = client.StartDump("shop", "8", token);
            Assert.False(File.Exists(File.ReadAllText(_temp.Combine("config-path"))));
            dump.Output.CopyTo(Stream.Null);
            Assert.Equal(0, dump.WaitForExit().Code);
        }

        Assert.False(Directory.Exists(Path.GetDirectoryName(File.ReadAllText(_temp.Combine("config-path")))));
        Assert.Contains("--db=shop", Args, StringComparison.Ordinal);
        Assert.Contains("--authenticationDatabase=admin", Args, StringComparison.Ordinal);
        Assert.DoesNotContain("test-secret", Args, StringComparison.Ordinal);
    }

    [Fact]
    public void Mongo_rejects_a_header_only_archive_even_on_exit_zero()
    {
        StubDbTool.Write(_temp, "mongodump", """
            for arg in "$@"; do
                case "$arg" in
                    --archive=*) path=$(printf '%s' "$arg" | cut -d= -f2-) ;;
                esac
            done
            printf '\155\342\231\201\013\000\000\000\002\141\000\002\000\000\000\377\377\377\377' > "$path"
            """);
        var error = Assert.Throws<DbException>(() => Mongo().StartDump("shop", "8", TestContext.Current.CancellationToken));
        Assert.Equal(Messages.DbMongoArchiveInvalid, error.Message);
        Assert.DoesNotContain("--config", Args, StringComparison.Ordinal);
        Assert.DoesNotContain("--username", Args, StringComparison.Ordinal);
    }

    private string Args => File.ReadAllText(_temp.Combine("args")).Trim();

    private FirebirdClient Firebird(string source) => new(
        new TaskDatabaseServer { Engine = DbEngines.Firebird, Port = 3111, DatabasePath = source, BinDir = _temp.Path },
        new DbAccount("operator", "test-secret"));

    private MongoDbClient Mongo(string? password = null, bool all = true) => new(
        new TaskDatabaseServer { Engine = DbEngines.MongoDb, BinDir = _temp.Path, AllDatabases = all },
        password is null ? null : new DbAccount("operator", password));
}
#endif
