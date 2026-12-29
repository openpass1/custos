using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service;
using Custos.Service.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

// Start the service on its own, without an administrative client or a second agent using its data.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DatabasePathCheckGroup
{
    public const string Name = "Database path check";
}

[Collection(DatabasePathCheckGroup.Name)]
public sealed class DatabasePathCheckTests
{
    [Fact]
    public async Task Database_checks_detect_a_missing_source_without_disclosing_its_name_or_creating_a_set()
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires the test agent's private database.");
        var token = TestContext.Current.CancellationToken;
        const string privateName = "confidential-customer.db";
        string source = Path.Combine(TestPlace.NewFolder("database-input"), privateName);
        string destination = TestPlace.NewFolder("database-target");
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Pooling = false }.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "CREATE TABLE orders(id INTEGER)";
            command.ExecuteNonQuery();
        }

        using var agent = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance);
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(TimeSpan.FromSeconds(60), token);
            var definition = ServiceTests.NewTask("Check database", Array.Empty<string>(), destination);
            definition.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = source }];
            var saved = agent.SaveTask(new TaskSaveRequest { Task = definition }, "lab", null);

            async Task<PathCheckInfo> Check()
            {
                agent.QueueTaskTest(saved.Id, includePreview: false);
                var snapshot = await ServiceFixture.WaitAsync(() => Task.FromResult(agent.GetSnapshot()),
                    state => state.States.Single(s => s.TaskId == saved.Id).SourceVolume?.PathCheck is not null);
                var state = snapshot.States.Single(s => s.TaskId == saved.Id);
                Assert.Null(state.LastRun);
                Assert.Empty(Directory.GetFileSystemEntries(destination));
                var check = Assert.IsType<PathCheckInfo>(state.SourceVolume?.PathCheck);
                Assert.True(check.Incomplete);
                Assert.Null(check.Preview);
                Assert.DoesNotContain(check.Destinations, line => line.Contains(privateName, StringComparison.Ordinal));
                Assert.DoesNotContain(privateName, await File.ReadAllTextAsync(check.ReportPath!, token), StringComparison.Ordinal);
                Assert.DoesNotContain(agent.GetRecentLog(), line => line.Text.Contains(privateName, StringComparison.Ordinal));
                return check;
            }

            Assert.False((await Check()).CheckFailed);
            File.Delete(source);
            Assert.True((await Check()).CheckFailed);
            Assert.False(File.Exists(source));
        }
        finally
        {
            await agent.StopAsync(token);
        }
    }
}
