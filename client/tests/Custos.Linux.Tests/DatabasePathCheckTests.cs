using Custos.Core;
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

        await WithAgentAsync(async agent =>
        {
            var definition = ServiceTests.NewTask("Check database", Array.Empty<string>(), destination);
            definition.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = source }];
            var saved = agent.SaveTask(new TaskSaveRequest { Task = definition }, "lab", null);

            async Task<PathCheckInfo> Check()
            {
                var check = await CheckAsync(agent, saved, includePreview: false);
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
        });
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Only_mixed_previews_warn_that_files_and_databases_are_captured_separately(bool files, bool database, bool unavailable)
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires the test agent's private database.");
        await WithAgentAsync(async agent =>
        {
            string[] sources = files ? [TestPlace.NewFolder("scope-files")] : [];
            if (files)
            {
                File.WriteAllText(Path.Combine(sources[0], "invoice.txt"), "order 41");
            }
            var task = ServiceTests.NewTask("Capture scope", sources, TestPlace.NewFolder("scope-target"));
            if (database)
            {
                string path = DatabaseAssessmentTests.CreateDatabase(TestPlace.NewFolder("scope-database"));
                task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = path }];
                if (unavailable)
                {
                    File.Delete(path);
                }
            }

            var saved = agent.SaveTask(new TaskSaveRequest { Task = task }, "lab", null);
            var check = await CheckAsync(agent, saved, includePreview: true);
            Assert.Equal(unavailable, check.CheckFailed);
            var summary = Assert.IsType<TaskPreviewSummary>(check.Preview);
            Assert.Equal(files ? 1 : 0, summary.SelectedFiles);
            Assert.Equal(database && !unavailable ? 1 : 0, summary.SelectedDatabases);
            var text = agent.ReadTaskPreview(new TaskPreviewRequest(saved.Id, saved.Revision, summary.Id)).Text;
            if (files && database)
            {
                Assert.Contains(Messages.MixedCaptureScope, text, StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain(Messages.MixedCaptureScope, text, StringComparison.Ordinal);
            }
        });
    }

    private static async Task<PathCheckInfo> CheckAsync(AgentService agent, TaskDefinition saved, bool includePreview)
    {
        agent.QueueTaskTest(saved.Id, includePreview);
        var snapshot = await ServiceFixture.WaitAsync(() => Task.FromResult(agent.GetSnapshot()),
            state => state.States.Single(s => s.TaskId == saved.Id).SourceVolume?.PathCheck is not null);
        var state = snapshot.States.Single(s => s.TaskId == saved.Id);
        Assert.Null(state.LastRun);
        Assert.Empty(Directory.GetFileSystemEntries(Assert.Single(saved.Destinations).Path));
        return Assert.IsType<PathCheckInfo>(state.SourceVolume?.PathCheck);
    }

    private static async Task WithAgentAsync(Func<AgentService, Task> test)
    {
        var token = TestContext.Current.CancellationToken;
        using var agent = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance);
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(TimeSpan.FromSeconds(60), token);
            await test(agent);
        }
        finally
        {
            await agent.StopAsync(token);
        }
    }
}
