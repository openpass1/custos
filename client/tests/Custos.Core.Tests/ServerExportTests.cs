#if !CUSTOS_LEGACY
using System.Text;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Core.Tests;

/// <summary>Exercise the actual tool boundary without a database installation or a real password.</summary>
public sealed class ServerExportTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("V:1\nD:0102\n")]
    [InlineData("V:1\nD:GG\nCUSTOS_DONE")]
    [InlineData("V:1\nD:FF\nCUSTOS_DONE")]
    [InlineData("V:1\nD:00\nCUSTOS_DONE\nerror")]
    [InlineData("untrusted response\nCUSTOS_DONE")]
    public void Incomplete_or_malformed_inventory_is_rejected(string result)
    {
        var ex = Assert.Throws<DbException>(() => ServerExport.ReadInventory(result, "test", new UTF8Encoding(false, true)));
        Assert.DoesNotContain("untrusted response", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DbEngines.SqlServer)]
    [InlineData(DbEngines.Oracle)]
    public void Server_side_exports_require_an_explicit_shared_folder(string engine)
    {
        var server = Server(engine);
        server.BackupDirectory = null;
        IDbClient client = engine == DbEngines.Oracle ? new OracleClient(server, null) : new SqlServerClient(server, null);
        var token = TestContext.Current.CancellationToken;
        var ex = Assert.Throws<DbException>(() => client.StartDump("SHOP", "19", token));
        Assert.Equal(Messages.DbStageDirectory, ex.Message);
    }

    [Fact]
    public void Sql_server_preserves_names_uses_TCP_and_keeps_password_off_the_command_line()
    {
        const string name = "База \nGO\n:var 'quoted' ";
        string hex = Convert.ToHexString(Encoding.Unicode.GetBytes(name));
        StubDbTool.Write(_temp, "sqlcmd", $$"""
            test "$SQLCMDPASSWORD" = 'test-secret'
            echo 'V:16.0.1'
            echo 'D:{{hex}}'
            echo CUSTOS_DONE
            """);
        var server = Server(DbEngines.SqlServer);
        server.Port = 1515;
        var client = new SqlServerClient(server, new DbAccount("operator", "test-secret"));
        var result = client.Inspect(TestContext.Current.CancellationToken);
        Assert.Equal(name, Assert.Single(result.Databases));
        Assert.True(result.CaseSensitiveNames);
        string args = File.ReadAllText(_temp.Combine("args"));
        Assert.Contains("-S tcp:127.0.0.1,1515", args, StringComparison.Ordinal);
        Assert.Contains("-U operator", args, StringComparison.Ordinal);
        Assert.DoesNotContain("test-secret", args, StringComparison.Ordinal);
        Assert.DoesNotContain("test-secret", File.ReadAllText(_temp.Combine("input")), StringComparison.Ordinal);
    }

    [Fact]
    public void Sql_server_verifies_a_copy_only_backup_and_rejects_missing_output()
    {
        StubDbTool.Write(_temp, "sqlcmd", "echo CUSTOS_DONE");
        const string name = "База\nGO\n:name $(tag)";
        var client = new SqlServerClient(Server(DbEngines.SqlServer), null);
        var token = TestContext.Current.CancellationToken;
        var ex = Assert.Throws<DbException>(() => client.StartDump(name, "16", token));
        Assert.Equal(Messages.DbOutputInvalid, ex.Message);
        string script = File.ReadAllText(_temp.Combine("input"));
        Assert.Contains("-E", File.ReadAllText(_temp.Combine("args")), StringComparison.Ordinal);
        Assert.DoesNotContain(name, script, StringComparison.Ordinal);
        Assert.Contains(Convert.ToHexString(Encoding.Unicode.GetBytes(name)), script, StringComparison.Ordinal);
        Assert.Contains("WITH COPY_ONLY, CHECKSUM", script, StringComparison.Ordinal);
        Assert.Contains("RESTORE VERIFYONLY FROM DISK = @file WITH CHECKSUM", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SHOP\n", "DATA_PUMP_DIR", "PDB1", "abc")]
    [InlineData("SHOP", "DIRECTORY'", "PDB1", "abc")]
    [InlineData("SHOP", "DATA_PUMP_DIR", "PDB1\n", "abc")]
    [InlineData("SHOP", "DATA_PUMP_DIR", "PDB1", "\"\n")]
    public void Oracle_rejects_unsafe_script_values_before_running_sqlplus(string user, string directory, string service, string password)
    {
        var server = Server(DbEngines.Oracle);
        server.ServiceName = service;
        server.DirectoryObject = directory;
        var client = new OracleClient(server, new DbAccount(user, password));
        var error = Assert.Throws<DbException>(() => client.Inspect(TestContext.Current.CancellationToken));
        Assert.Contains(error.Message, new[] { Messages.DbOracleAccount, Messages.DbOracleService });
    }

    [Fact]
    public void Oracle_uses_the_server_version_regardless_of_localized_product_branding()
    {
        StubDbTool.Write(_temp, "sqlplus", """
            grep -q DBMS_UTILITY.DB_VERSION input
            echo V:23.0.0.0.0
            echo D:53484F50
            echo CUSTOS_DONE
            """);
        var client = new OracleClient(Server(DbEngines.Oracle), new DbAccount("SHOP", "test-secret"));
        var result = client.Inspect(TestContext.Current.CancellationToken);
        Assert.Equal("23.0.0.0.0", result.Version);
        Assert.Equal("SHOP", Assert.Single(result.Databases));
    }

    [Fact]
    public void Oracle_exports_one_schema_with_flashback_and_checks_job_errors_and_file_type()
    {
        StubDbTool.Write(_temp, "sqlplus", """
            f=$(sed -n "s/.*ADD_FILE(h, '\([^']*\)',.*/\1/p" input)
            test -n "$f"
            printf 'Data Pump test' > "$f"
            echo CUSTOS_DONE
            """);
        var client = new OracleClient(Server(DbEngines.Oracle), new DbAccount("SHOP", "test-&secret"));
        using (var dump = client.StartDump("SHOP", "19", TestContext.Current.CancellationToken))
        {
            Assert.Single(Directory.GetFiles(_temp.Path, "*.dmp"));
            dump.Output.CopyTo(Stream.Null);
            Assert.Equal(0, dump.WaitForExit().Code);
        }

        Assert.Empty(Directory.GetFiles(_temp.Path, "*.dmp"));
        Assert.DoesNotContain("test-&secret", File.ReadAllText(_temp.Combine("args")), StringComparison.Ordinal);
        string script = File.ReadAllText(_temp.Combine("input"));
        Assert.Contains("SET DEFINE OFF\nCONNECT SHOP/\"test-&secret\"@//127.0.0.1:1521/PDB1", script, StringComparison.Ordinal);
        Assert.Contains("FROM all_directories", script, StringComparison.Ordinal);
        Assert.Contains("SCHEMA_EXPR', 'IN (''SHOP'')'", script, StringComparison.Ordinal);
        Assert.Contains("'FLASHBACK_TIME', 'SYSTIMESTAMP'", script, StringComparison.Ordinal);
        Assert.Contains("status.job_status.error_count", script, StringComparison.Ordinal);
        Assert.Contains("GET_DUMPFILE_INFO", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelling_Oracle_stops_only_the_same_Data_Pump_job_and_discards_the_partial_export()
    {
        StubDbTool.Write(_temp, "sqlplus", """
            if grep -q 'DBMS_DATAPUMP.STOP_JOB' input; then
              sed -n "s/.*job_name = '\([^']*\)'.*/\1/p" input > stopped
              echo CUSTOS_DONE
            else
              f=$(sed -n "s/.*ADD_FILE(h, '\([^']*\)',.*/\1/p" input)
              printf 'partial' > "$f"
              sed -n "s/.*job_name => '\([^']*\)'.*/\1/p" input > started
              touch running
              sleep 30
            fi
            """);
        var client = new OracleClient(Server(DbEngines.Oracle), new DbAccount("SHOP", "test-secret"));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(TimeSpan.FromSeconds(10));
        var export = Task.Run(() =>
        {
            using var dump = client.StartDump("SHOP", "19", cancel.Token);
        }, cancel.Token);
        while (!File.Exists(_temp.Combine("running")) && !export.IsCompleted)
        {
            await Task.Delay(20, cancel.Token);
        }

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        string job = File.ReadAllText(_temp.Combine("started"));
        Assert.StartsWith("CUSTOS_", job, StringComparison.Ordinal);
        Assert.Equal(job, File.ReadAllText(_temp.Combine("stopped")));
        Assert.Empty(Directory.GetFiles(_temp.Path, "*.dmp"));
    }

    [Fact]
    public void Oracle_never_includes_failed_connect_output_in_errors()
    {
        StubDbTool.Write(_temp, "sqlplus", "cat input; cat input >&2; exit 1");
        var client = new OracleClient(Server(DbEngines.Oracle), new DbAccount("SHOP", "test-secret"));
        var error = Assert.Throws<DbException>(() => client.Inspect(TestContext.Current.CancellationToken));
        Assert.DoesNotContain("test-secret", error.ToString(), StringComparison.Ordinal);
    }

    private TaskDatabaseServer Server(string engine) => new()
    {
        Engine = engine,
        BinDir = _temp.Path,
        ServiceName = "PDB1",
        DirectoryObject = "DATA_PUMP_DIR",
        BackupDirectory = _temp.Path,
    };
}
#endif
