using Custos.Core.Databases;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class DatabaseDiscoveryTests
{
    [Fact]
    public void Server_processes_and_client_installations_are_distinct()
    {
        using var temp = new TempFolder();
        void Tool(string relative) => temp.WriteFile(DbTools.ExeName(relative), string.Empty, DateTime.UtcNow);
        Tool("Program Files/Microsoft SQL Server/Client SDK/ODBC/170/Tools/Binn/sqlcmd");
        Tool("Program Files/MongoDB/Tools/100/bin/mongodump");
        Tool("Program Files/Firebird/Firebird_4_0/gbak");
        Tool("Oracle/product/19c/dbhome_1/bin/sqlplus");
        Tool("Oracle/product/21c/bin/tnslsnr");
        Tool("Firebird/data/gbak");
        Tool("SQLite/sqlite3");
        var folders = DbServerFinder.Scan([temp.Path], TestContext.Current.CancellationToken);
        var result = new DbFindResult();
        DbServerFinder.AddInstallations(result, folders);
        Assert.Equal(4, result.Servers.Count);
        foreach (string engine in new[] { DbEngines.SqlServer, DbEngines.MongoDb, DbEngines.Firebird, DbEngines.Oracle })
        {
            var server = Assert.Single(result.Servers, s => s.Engine == engine);
            Assert.False(server.Running);
            Assert.NotNull(DbTools.DumpTool(server.BinDir, engine));
        }

        Assert.DoesNotContain(DbServerFinder.ServerProcesses, p => p.Engine is DbEngines.Sqlite or DbEngines.Oracle);
        Assert.DoesNotContain(DbServerFinder.ServerProcesses, p => p.Process is "mongosh" or "sqlcmd" or "gbak");
    }

    [Fact]
    public void A_shared_folder_does_not_hide_other_tools()
    {
        using var temp = new TempFolder();
        foreach (string tool in new[] { "pg_dump", "sqlcmd", "mongodump", "sqlplus", "gbak" })
        {
            temp.WriteFile("OSPanel/bin/" + DbTools.ExeName(tool), string.Empty, DateTime.UtcNow);
        }

        var folders = DbServerFinder.Scan([temp.Path], TestContext.Current.CancellationToken);
        var result = new DbFindResult();
        DbServerFinder.AddInstallations(result, folders);
        Assert.Equal(5, result.Servers.Count);
        Assert.Equal(5, result.Servers.Select(s => s.Engine).Distinct().Count());
    }

    [Fact]
    public void Running_server_can_use_a_separately_installed_client_without_guessing_between_versions()
    {
        using var temp = new TempFolder();
        var result = new DbFindResult();
        var running = new DbCandidate { Engine = DbEngines.SqlServer, Running = true, BinDir = temp.Path, Port = 48001 };
        result.Servers.Add(running);
        var client = new DbBinFolder(DbEngines.SqlServer, temp.Combine("tools"), "18");
        DbServerFinder.AddInstallations(result, [client]);
        Assert.Same(running, Assert.Single(result.Servers));
        Assert.Equal(client.BinDir, running.BinDir);
        Assert.Null(running.Version);
        Assert.Equal(48001, running.Port);

        DbServerFinder.AddInstallations(result, [client, client with { BinDir = temp.Combine("tools2") }]);
        Assert.Empty(running.BinDir);
        Assert.Equal(3, result.Servers.Count);
        Assert.Same(running, Assert.Single(result.Servers, candidate => candidate.Running));
    }

    [Fact]
    public void Sql_server_prefers_the_observed_regular_listener_and_does_not_guess_a_dynamic_port()
    {
        const string host = "127.0.0.1";
        Assert.Null(DbServerFinder.Listener(DbEngines.SqlServer, []));
        Assert.Null(DbServerFinder.Listener(DbEngines.SqlServer, [(host, 1434)]));
        Assert.Null(DbServerFinder.Listener(DbEngines.SqlServer, [(host, 40120), (host, 50000)]));
        Assert.Equal((host, 1433), DbServerFinder.Listener(DbEngines.SqlServer, [(host, 1434), (host, 5022), (host, 1433)]));
        Assert.Equal((host, 40120), DbServerFinder.Listener(DbEngines.SqlServer, [(host, 1434), (host, 40120), ("::1", 40120)]));
        Assert.Equal((host, 3307), DbServerFinder.Listener(DbEngines.MySql, [(host, 33060), (host, 3307)]));
    }
}
