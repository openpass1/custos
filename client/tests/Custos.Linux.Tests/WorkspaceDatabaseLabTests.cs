using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Service;
using Custos.Service.Agent;
using Custos.Service.Platform;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

/// <summary>One disposable, networkless container per engine. Only the signed control panel is simulated.</summary>
public sealed class WorkspaceDatabaseLabTests
{
    private const string Source = "Бухгалтерия 1С";
    private const string Neighbour = "Пустая база 1С";
    private const string Target = "Проверка 1С";
    private const string Original = "Счёт №7";
    private const string Changed = "Исправлено №8";

    [Fact]
    public async Task Owner_can_restore_one_selected_database_from_the_older_verified_zip()
    {
        string engine = Environment.GetEnvironmentVariable("CUSTOS_WORKSPACE_DATABASE_LAB") ?? string.Empty;
        Assert.SkipUnless(engine is DbEngines.PostgreSql or DbEngines.MariaDb or DbEngines.MySql, "Only in the disposable database lab.");
        Assert.True(TestPlace.IsRoot && !TestPlace.Installed && File.Exists("/.dockerenv"));
        Assert.True(File.Exists("/run/custos-workspace-database-lab"));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        var token = limit.Token;
        bool postgres = engine == DbEngines.PostgreSql;
        string admin = postgres ? "postgres" : "mysql";
        string quoted = postgres ? "\"" : "`";
        Task<string> Query(string database, string sql) => SqlAsync(engine, database, Encoding.UTF8.GetBytes(sql), token);
        Task<string> Create(string name) => Query(admin, $"CREATE DATABASE {quoted}{name}{quoted};");
        await Create(Source);
        await Create(Neighbour);
        await Query(Source, $"CREATE TABLE invoices (id integer PRIMARY KEY, label varchar(60)); INSERT INTO invoices VALUES (7, '{Original}');");

        var server = new FakeMonitorServer { Status = "approved" };
        var panel = new WorkspaceLabPanel(server, "database", token);
        using var agent = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance)
        {
            TestMonitorClient = new MonitorClient(server),
        };
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(token);
            string root = TestPlace.NewFolder("billing");
            var snapshot = agent.GetSnapshot();
            Assert.Empty(snapshot.Tasks);
            snapshot.Settings.CheckUpdates = false;
            agent.SaveSettings(snapshot.Settings, "lab", isAdmin: true);
            agent.ConnectServer(FakeMonitorServer.Url, server.Code, "lab", [root], workspaceHelper: false, workspaceDatabase: true);
            await panel.WaitForGrantAsync();
            WorkspaceTests.VerifyLegacyReconnect(agent, server.Code, root);

            var discovery = await panel.DatabaseAsync(new { action = "discover" });
            var instance = Assert.Single(discovery["instances"]!.AsArray(), entry => entry!["engine"]!.GetValue<string>() == engine)!;
            Assert.True(instance["ready"]!.GetValue<bool>(), discovery.ToJsonString());
            string instanceId = instance["id"]!.GetValue<string>();
            var inspected = await panel.DatabaseAsync(new { action = "inspect", instance_id = instanceId });
            var entries = inspected["databases"]!.AsArray();
            Assert.Contains(entries, e => e!["name"]!.GetValue<string>() == Neighbour);
            string selected = Assert.Single(entries, e => e!["name"]!.GetValue<string>() == Source)!["id"]!.GetValue<string>();
            string[] ids = [selected];
            var trial = await panel.DatabaseAsync(new { action = "trial", instance_id = instanceId, ids });
            Assert.Equal(Source, Assert.Single(trial["databases"]!.AsArray())!["name"]!.GetValue<string>());
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
            Assert.Empty(agent.GetSnapshot().Tasks);

            var plan = await panel.DatabaseAsync(new
            {
                action = "plan", instance_id = instanceId, ids, name = "Копия 1С", destinations = new[] { root }, hour = -1, format = "zip",
            });
            Assert.Equal(selected, Assert.Single(plan["databases"]!.AsArray())!["id"]!.GetValue<string>());
            Assert.Equal(root, Assert.Single(plan["destinations"]!.AsArray())!.GetValue<string>());
            var saved = await panel.DatabaseAsync(new { action = "save", confirmation = plan["confirmation"]!.GetValue<string>() });
            string taskId = saved["task_id"]!.GetValue<string>();
            var task = Assert.Single(agent.GetSnapshot().Tasks);
            Assert.Equal(taskId, task.Id);
            var db = Assert.Single(task.DbServers);
            Assert.False(db.AllDatabases);
            Assert.Null(db.CredentialId);
            Assert.Equal(Source, Assert.Single(db.Include));
            Assert.Equal(root, Assert.Single(task.Destinations).Path);

            async Task<RunRecord> RunAsync(string? previous)
            {
                await panel.DatabaseAsync(new { action = "run", task_id = taskId });
                RunRecord? run = null;
                await Waiting.Until(() =>
                {
                    run = Assert.Single(agent.GetSnapshot().States).LastRun;
                    return run?.FinishedAt is not null && run.RunId != previous;
                }, "workspace database run");
                Assert.NotNull(run);
                Assert.True(run.Status == RunStatuses.Success, run.ErrorMessage ?? run.Status);
                Assert.True(run.Verify is { Ok: true, SetsChecked: 1 });
                var result = Assert.Single(run.Databases);
                Assert.True(result.Ok && result.Bytes > 0);
                Assert.Equal(Source, result.Name);
                return run;
            }

            var first = await RunAsync(null);
            await Query(Source, $"UPDATE invoices SET label = '{Changed}' WHERE id = 7;");
            var second = await RunAsync(first.RunId);
            var sets = agent.ListRestoreSets(new RestoreListRequest { TaskId = taskId });
            Assert.Empty(sets.Problems);
            Assert.Equal(2, sets.Sets.Count);
            var original = Assert.Single(sets.Sets, s => s.Header.RunId == first.RunId);
            var dump = Assert.Single(original.Header.Databases);
            Assert.True(dump.Ok);
            Assert.Equal(Source, dump.Name);
            Assert.NotNull(dump.File);
            using (var zip = ZipFile.OpenRead(original.Location))
            {
                var sql = Assert.Single(zip.Entries, entry => entry.Name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(dump.File, sql.FullName);
                await using var stream = sql.Open();
                Assert.Equal(dump.Sha256, Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token)));
            }

            var list = await panel.RestoreAsync(CommandKinds.RestoreList, new { task_id = taskId });
            Assert.False(list["partial"]!.GetValue<bool>());
            Assert.Equal(2, list["sets"]!.AsArray().Count);
            var point = Assert.Single(list["sets"]!.AsArray(), s => s!["set_run_id"]!.GetValue<string>() == first.RunId)!;
            Assert.Equal("zip", point["storage"]!.GetValue<string>());
            Assert.Equal(1, point["destination_number"]!.GetValue<int>());
            var started = await panel.RestoreAsync(CommandKinds.RestoreStart, new
            {
                task_id = taskId, set_run_id = first.RunId, destination_id = point["destination_id"]!.GetValue<string>(),
            });
            string jobId = started["job"]!["job_id"]!.GetValue<string>();
            var status = await panel.RestoreAsync(CommandKinds.RestoreStatus, new { task_id = taskId, job_id = jobId });
            Assert.Equal(RunStatuses.Success, status["job"]!["state"]!.GetValue<string>());
            string output = MonitorRestoreFiles.Output(Guid.Parse(jobId));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(output));
            string restored = Assert.Single(Directory.EnumerateFiles(output, "*.sql", SearchOption.AllDirectories));
            byte[] data = await File.ReadAllBytesAsync(restored, token);
            Assert.Equal(dump.Sha256, Convert.ToHexStringLower(SHA256.HashData(data)));

            // Until the separate owner request, even the authorized OS recipient cannot see the data.
            const string pickup = "/srv/custos-restores";
            Assert.Empty(Directory.GetFileSystemEntries(pickup));
            Assert.NotEqual(0, Tool.Run("runuser", ["-u", "custos-recipient", "--", "test", "-r", restored]).ExitCode);
            Assert.Equal(task.Revision, status["job"]!["export_task_revision"]!.GetValue<int>());
            string approval = server.To("agent/heartbeat").Last().Json["restore_export"]!.GetValue<string>();
            var panelReply = server.Reply!;
            server.Reply = request => request.Path.EndsWith("/restore-export", StringComparison.Ordinal)
                && request.SignatureValid && request.Json["job_id"]!.GetValue<string>() == jobId
                && request.Json["task_id"]!.GetValue<string>() == taskId && request.Json["approval"]!.GetValue<string>() == approval
                ? new FakeMonitorServer.Answer(200, """{"permitted":true}""") : panelReply(request);
            var exported = await panel.RestoreAsync(CommandKinds.RestoreExport, new
            {
                task_id = taskId, job_id = jobId, task_revision = task.Revision, approval,
            });
            string archive = Assert.Single(Directory.GetFiles(pickup));
            Assert.Equal($"{pickup}/{jobId}.zip", archive);
            Assert.Equal((UnixFileMode)0x1a0, File.GetUnixFileMode(archive));
            var copied = Tool.Run("runuser", ["-u", "custos-recipient", "--", "sha256sum", "--", archive]);
            Assert.Equal(0, copied.ExitCode);
            Assert.Equal(exported["export"]!["sha256"]!.GetValue<string>(), copied.Output.Split(' ')[0]);
            Assert.NotEqual(0, Tool.Run("runuser", ["-u", "nobody", "--", "test", "-r", archive]).ExitCode);
            using var handoff = ZipFile.OpenRead(archive);
            var restoredDump = Assert.Single(handoff.Entries, file => file.Name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase));
            await using var input = restoredDump.Open();
            using var collected = new MemoryStream();
            await input.CopyToAsync(collected, token);
            Assert.Equal(data, collected.ToArray());

            // Only the lab administrator imports the bytes from the pickup ZIP into an isolated database.
            await Create(Target);
            await SqlAsync(engine, Target, collected.ToArray(), token);
            const string select = "SELECT label FROM invoices WHERE id = 7;";
            Assert.Equal(Original, await Query(Target, select));
            Assert.Equal(Changed, await Query(Source, select));
            string schema = postgres ? "'public'" : "DATABASE()";
            Assert.Equal("0", await Query(Neighbour, $"SELECT count(*) FROM information_schema.tables WHERE table_schema = {schema};"));
            Assert.NotEqual(first.RunId, second.RunId);
            Assert.All(server.Reports(), report => Assert.True(report.SignatureValid));
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
        }
    }

    internal static async Task<string> SqlAsync(string engine, string database, ReadOnlyMemory<byte> sql, CancellationToken token)
    {
        var start = new ProcessStartInfo(engine switch
        {
            DbEngines.PostgreSql => "/usr/sbin/runuser",
            DbEngines.MySql => "/usr/bin/mysql",
            DbEngines.MariaDb => "/usr/bin/mariadb",
            _ => throw new ArgumentOutOfRangeException(nameof(engine)),
        })
        {
            WorkingDirectory = "/", UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false),
        };
        string[] args = engine == DbEngines.PostgreSql
            ? ["-u", "postgres", "--", "/usr/lib/postgresql/15/bin/psql", "-X", "-w", "-qAt", "-v", "ON_ERROR_STOP=1",
                "--host=/run/postgresql", "--port=5432", "--dbname", database]
            : ["--no-defaults", "--protocol=SOCKET", "--socket=/run/mysqld/mysqld.sock", "--user=root", "--batch",
                "--skip-column-names", "--default-character-set=utf8mb4", database];
        foreach (string value in args)
        {
            start.ArgumentList.Add(value);
        }
        using var process = Process.Start(start)!;
        using var stop = token.Register(() => { if (!process.HasExited) { process.Kill(entireProcessTree: true); } });
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        await process.StandardInput.BaseStream.WriteAsync(sql, token);
        process.StandardInput.Close();
        await process.WaitForExitAsync(token);
        Assert.True(process.ExitCode == 0, await errors);
        return (await output).Trim();
    }
}
