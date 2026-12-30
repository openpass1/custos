using System.Text.Json;
using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Cli;
using Microsoft.Data.Sqlite;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class TaskPreviewTests(ServiceFixture service)
{
    private Task<TaskPreviewResult> ReadAsync(TaskDefinition task, TaskPreviewSummary summary) =>
        service.RequestAsync(PipeProtocol.Methods.TaskPreview, new TaskPreviewRequest(task.Id, task.Revision, summary.Id),
            IpcJsonContext.Default.TaskPreviewRequest, IpcJsonContext.Default.TaskPreviewResult);

    [Fact]
    public async Task Selection_matches_the_restored_files_and_keeps_examples_private()
    {
        string source = TestPlace.NewFolder("scope-src");
        string target = TestPlace.NewFolder("scope-dst");
        string direct = Path.Combine(TestPlace.NewFolder("single"), "private.log");
        File.WriteAllText(direct, "explicit");
        File.WriteAllText(Path.Combine(source, "keep.txt"), "ok");
        File.WriteAllText(Path.Combine(source, "canary.log"), "skip");
        var nested = Directory.CreateDirectory(Path.Combine(source, "cache"));
        File.WriteAllText(Path.Combine(nested.FullName, "hidden.txt"), "skip");
        var definition = ServiceTests.NewTask("Scope", source, target);
        definition.Sources.Add(new TaskSource { Kind = SourceKinds.File, Path = direct });
        definition.Filters.ExcludeDirs.Add("cache");
        var task = await service.SaveAsync(definition);
        string cli = await CliProcess.RunAsync(0, ["test", "--preview", task.Id], cancellationToken: TestContext.Current.CancellationToken);
        var snapshot = await service.SnapshotAsync();
        var state = snapshot.States.Single(s => s.TaskId == task.Id);
        var check = Assert.IsType<PathCheckInfo>(state.SourceVolume?.PathCheck);
        var summary = Assert.IsType<TaskPreviewSummary>(check.Preview);
        Assert.Equal(2, summary.SelectedFiles);
        Assert.Equal(2, summary.ExcludedEntries);
        Assert.Null(state.LastRun);
        Assert.Empty(Directory.GetFileSystemEntries(target));
        Assert.DoesNotContain("canary.log", JsonSerializer.Serialize(snapshot, IpcJsonContext.Default.AgentSnapshot), StringComparison.Ordinal);
        Assert.DoesNotContain("canary.log", File.ReadAllText(check.ReportPath!), StringComparison.Ordinal);
        Assert.Contains(Messages.Format(Messages.SelectionDirect, direct), cli, StringComparison.Ordinal);
        Assert.Contains(Messages.Format(Messages.SelectionMask, "*.log"), cli, StringComparison.Ordinal);
        Assert.Contains("canary.log", cli, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden.txt", cli, StringComparison.Ordinal);
        Assert.Contains(Messages.SelectionRestore, cli, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.MixedCaptureScope, cli, StringComparison.Ordinal);
        Assert.Contains(Messages.ForecastAlwaysFull, cli, StringComparison.Ordinal);

        string status = await CliProcess.RunAsync(0, ["test", "--status", "--preview", task.Id], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains((await ReadAsync(task, summary)).Text, status, StringComparison.Ordinal);
        foreach (string output in new[] { cli, status })
        {
            Assert.Contains($"custos restore list --task {task.Id}", output, StringComparison.Ordinal);
            Assert.Contains($"custos restore start --task {task.Id} --set RUN_ID --to EMPTY_FOLDER --existing skip", output, StringComparison.Ordinal);
            Assert.Contains("--destination DEST_ID", output, StringComparison.Ordinal);
        }
        var run = await service.RunAsync(task.Id);
        Assert.Equal(RunStatuses.Success, run.Status);
        Assert.Equal(summary.SelectedFiles, run.FilesProcessed);
        string returned = TestPlace.NewFolder("scope-recovered");
        string list = await CliProcess.RunAsync(0, ["restore", "list", "--task", task.Id], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(run.RunId, list, StringComparison.Ordinal);
        Assert.Equal(0, await Commands.RunAsync(["restore", "start", "--task", task.Id, "--set", run.RunId, "--to", returned, "--existing", "skip"]));
        string[] names = Directory.GetFiles(returned, "*", SearchOption.AllDirectories);
        Assert.Equal("explicit", File.ReadAllText(Assert.Single(names, f => Path.GetFileName(f) == "private.log")));
        Assert.Equal("ok", File.ReadAllText(Assert.Single(names, f => Path.GetFileName(f) == "keep.txt")));
        Assert.DoesNotContain(names, f => Path.GetFileName(f) is "canary.log" or "hidden.txt");
    }

    [Fact]
    public async Task The_scan_is_bounded_escapes_control_characters_and_expires_on_retest_or_save()
    {
        var (source, destination) = ServiceTests.Folders("scope-limit");
        string lineBreak = "line\nbreak\u2028\u2029\u202e.log";
        File.WriteAllText(Path.Combine(source, lineBreak), "ignore");
        for (int i = 0; i < 80; i++)
        {
            File.WriteAllText(Path.Combine(source, $"ok-{i}.txt"), "include");
        }

        var task = await service.SaveAsync(ServiceTests.NewTask("Preview expiry", source, destination));
        async Task<TaskPreviewSummary> Check()
        {
            Assert.Equal(0, await Commands.RunAsync(["test", task.Id]));
            return Assert.IsType<TaskPreviewSummary>((await service.SnapshotAsync()).States.Single(s => s.TaskId == task.Id).SourceVolume?.PathCheck?.Preview);
        }

        var first = await Check();
        Assert.Equal(80 + ServiceTests.Files.Length, first.SelectedFiles);
        var text = (await ReadAsync(task, first)).Text;
        Assert.Contains(Messages.SelectionSamples, text, StringComparison.Ordinal);
        Assert.DoesNotContain(lineBreak, text, StringComparison.Ordinal);
        Assert.Contains(@"line\u000Abreak\u2028\u2029\u202E.log", text, StringComparison.Ordinal);
        var next = await Check();
        Assert.NotEqual(first.Id, next.Id);
        var stale = await Assert.ThrowsAsync<ServiceRequestException>(() => ReadAsync(task, first));
        Assert.Equal(PipeProtocol.Errors.Conflict, stale.Code);
        task.Comment = "another revision";
        await service.SaveAsync(task, task.Revision);
        var changed = await Assert.ThrowsAsync<ServiceRequestException>(() => ReadAsync(task, next));
        Assert.Equal(PipeProtocol.Errors.Conflict, changed.Code);
    }

    [Fact]
    public async Task Two_folders_on_one_volume_are_not_independent_and_a_missing_source_is_reported()
    {
        var (source, destination) = ServiceTests.Folders("scope-targets");
        var task = ServiceTests.NewTask("Shared volume", source, destination);
        task.Destinations.Add(new TaskDestination { Path = TestPlace.NewFolder("scope-second") });
        string missing = Path.Combine(TestPlace.NewFolder("scope-missing"), "required");
        task.Sources.Add(new TaskSource { Kind = SourceKinds.Folder, Path = missing });
        task = await service.SaveAsync(task);
        Assert.Equal(2, await Commands.RunAsync(["test", "--preview", task.Id]));
        var check = (await service.SnapshotAsync()).States.Single(s => s.TaskId == task.Id).SourceVolume!.PathCheck!;
        Assert.True(check.CheckFailed);
        var summary = Assert.IsType<TaskPreviewSummary>(check.Preview);
        Assert.True(summary.SharedVolume);
        var text = (await ReadAsync(task, summary)).Text;
        Assert.Contains(Messages.SelectionVolumeWarning, text, StringComparison.Ordinal);
        Assert.Contains(missing, text, StringComparison.Ordinal);
        Assert.Contains(Messages.SelectionPartial, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Database_preview_matches_the_actual_dump_and_does_not_export_during_a_test()
    {
        string path = Path.Combine(TestPlace.NewFolder("scope-database"), "Customer orders.DB");
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "CREATE TABLE orders(id INTEGER); INSERT INTO orders VALUES (41);";
            command.ExecuteNonQuery();
        }
        string target = TestPlace.NewFolder("scope-export");
        var task = ServiceTests.NewTask("Scope database", Array.Empty<string>(), target);
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = path }];
        task = await service.SaveAsync(task);
        string text = await CliProcess.RunAsync(2, ["test", "--preview", task.Id], cancellationToken: TestContext.Current.CancellationToken);
        var check = (await service.SnapshotAsync()).States.Single(s => s.TaskId == task.Id).SourceVolume!.PathCheck!;
        Assert.False(check.CheckFailed);
        Assert.True(check.Incomplete);
        Assert.Equal(1, check.Preview!.SelectedDatabases);
        Assert.Equal(0, check.Preview.MissingDatabases);
        Assert.Empty(Directory.GetFileSystemEntries(target));
        Assert.Contains("db/sqlite/Customer_orders.sqlite", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.MixedCaptureScope, text, StringComparison.Ordinal);
        var run = await service.RunAsync(task.Id);
        Assert.Equal(RunStatuses.Success, run.Status);
        Assert.Single(Directory.GetFiles(target, "Customer_orders.sqlite", SearchOption.AllDirectories));
        string returned = TestPlace.NewFolder("scope-db-returned");
        Assert.Equal(0, await Commands.RunAsync(["restore", "start", "--from", target, "--set", run.RunId, "--to", returned]));
        string copy = Assert.Single(Directory.GetFiles(returned, "Customer_orders.sqlite", SearchOption.AllDirectories));
        using var restored = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = copy, Pooling = false, Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        restored.Open();
        using var query = restored.CreateCommand();
        query.CommandText = "SELECT id FROM orders";
        Assert.Equal(41L, query.ExecuteScalar());
    }

    [Theory]
    [InlineData(ArchiveFormats.None, false)]
    [InlineData(ArchiveFormats.Zip, true)]
    [InlineData(ArchiveFormats.SevenZip, true)]
    public async Task A_flattened_database_job_cannot_store_source_files_in_the_dump_directory(string format, bool deleteEmptyDirs)
    {
        string source = TestPlace.NewFolder("scope-mixed");
        string path = Path.Combine(TestPlace.NewFolder("scope-db"), "catalog.sqlite");
        using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "CREATE TABLE products(id INTEGER)";
            command.ExecuteNonQuery();
        }
        Directory.CreateDirectory(Path.Combine(source, "DB"));
        File.WriteAllText(Path.Combine(source, "DB", "private.txt"), "not a dump");
        string destination = TestPlace.NewFolder("scope-mixed-out");
        var task = ServiceTests.NewTask("Mixed input", source, destination);
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = path }];
        task.Archive.Format = format;
        task.Layout.KeepTopDir = false;
        task.Layout.DeleteEmptyDirs = deleteEmptyDirs;
        task = await service.SaveAsync(task);
        var token = TestContext.Current.CancellationToken;
        string preview = await CliProcess.RunAsync(2, ["test", "--preview", task.Id], cancellationToken: token);
        Assert.Single(preview.Split(Environment.NewLine), line => line == Messages.MixedCaptureScope);
        string status = await CliProcess.RunAsync(2, ["test", "--status", task.Id], cancellationToken: token);
        Assert.Contains(Messages.MixedCaptureScope, status, StringComparison.Ordinal);
        var check = (await service.SnapshotAsync()).States.Single(s => s.TaskId == task.Id).SourceVolume!.PathCheck!;
        Assert.True(check.CheckFailed);
        Assert.Contains(Messages.Format(Messages.DbFolderTaken, source),
            (await ReadAsync(task, check.Preview!)).Text, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(destination));
    }

    [Theory]
    [InlineData(ArchiveFormats.None, false)]
    [InlineData(ArchiveFormats.None, true)]
    [InlineData(ArchiveFormats.Zip, false)]
    [InlineData(ArchiveFormats.SevenZip, false)]
    public async Task A_preview_rejects_two_flattened_files_with_the_same_stored_name(string format, bool noVolumeProfile)
    {
        string destination = TestPlace.NewFolder("scope-archive");
        // A destination containing a source is rejected before a volume profile can be added.
        // Conflicting source names must still be detected even when no destination was inspected.
        string first = noVolumeProfile ? Directory.CreateDirectory(Path.Combine(destination, "first")).FullName : TestPlace.NewFolder("scope-first");
        string second = TestPlace.NewFolder("scope-second");
        File.WriteAllText(Path.Combine(first, "report.txt"), "January");
        File.WriteAllText(Path.Combine(second, "report.txt"), "February");
        var task = ServiceTests.NewTask("Overlapping archive", [first, second], destination);
        task.Archive.Format = format;
        task.Layout.KeepTopDir = false;
        task = await service.SaveAsync(task);

        Assert.Equal(2, await Commands.RunAsync(["test", "--preview", task.Id]));
        var check = (await service.SnapshotAsync()).States.Single(s => s.TaskId == task.Id).SourceVolume!.PathCheck!;
        Assert.True(check.UnresolvedIssues > 0);
        Assert.Contains(Messages.Format(Messages.PathCheckClash, Path.Combine(first, "report.txt")),
            (await ReadAsync(task, check.Preview!)).Text, StringComparison.Ordinal);
        if (noVolumeProfile)
        {
            Assert.True(check.CheckFailed);
            Assert.Equal(first, Assert.Single(Directory.GetFileSystemEntries(destination)));
            Assert.Equal("January", File.ReadAllText(Path.Combine(first, "report.txt")));
        }
        else
        {
            Assert.Empty(Directory.GetFileSystemEntries(destination));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_agent_rejects_an_overlapping_mirror_before_creating_a_probe_folder(bool throughLink)
    {
        string source = TestPlace.NewFolder("scope-mirror");
        string root = throughLink ? Directory.CreateSymbolicLink(Path.Combine(TestPlace.NewFolder("scope-link"), "alias"), source).FullName : source;
        string nested = Path.Combine(root, "unsafe");
        var task = ServiceTests.NewTask("Overlapping mirror", source, nested);
        task.BackupType = BackupTypes.Mirror;
        task.MirrorMode = MirrorModes.Safe;
        task = await service.SaveAsync(task);
        Assert.Equal(2, await Commands.RunAsync(["test", "--preview", task.Id]));
        var check = (await service.SnapshotAsync()).States.Single(s => s.TaskId == task.Id).SourceVolume!.PathCheck!;
        Assert.True(check.CheckFailed);
        Assert.Contains(Messages.Format(Messages.MirrorOverlapsSource, nested, source),
            (await ReadAsync(task, check.Preview!)).Text, StringComparison.Ordinal);
        Assert.False(Directory.Exists(nested));
    }

    [Fact]
    public async Task Only_a_local_administrator_can_read_a_selection()
    {
        Assert.SkipWhen(service.Hello.IsAdmin, "Run this case as a non-administrator.");
        var error = await Assert.ThrowsAsync<ServiceRequestException>(() => service.RequestAsync(PipeProtocol.Methods.TaskPreview,
            new TaskPreviewRequest(Guid.NewGuid().ToString(), 1, "unknown"), IpcJsonContext.Default.TaskPreviewRequest, IpcJsonContext.Default.TaskPreviewResult));
        Assert.Equal(PipeProtocol.Errors.Forbidden, error.Code);
    }

    [Fact]
    public async Task A_new_connection_cannot_obtain_file_names_without_the_program_password()
    {
        Assert.SkipWhen(TestPlace.Installed, "Only the isolated service may change its program password.");
        var (source, destination) = ServiceTests.Folders("scope-secret");
        File.WriteAllText(Path.Combine(source, "not-in-output.log"), "skipped");
        var task = await service.SaveAsync(ServiceTests.NewTask("Local preview", source, destination));
        Assert.Equal(0, await Commands.RunAsync(["test", task.Id]));
        await service.RequestAsync(PipeProtocol.Methods.PasswordSet, new PasswordRequest { Password = Guid.NewGuid().ToString("N") },
            IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult);
        try
        {
            string status = await CliProcess.RunAsync(1, ["test", "--status", "--preview", task.Id], cancellationToken: TestContext.Current.CancellationToken);
            Assert.DoesNotContain("not-in-output.log", status, StringComparison.Ordinal);
        }
        finally
        {
            await service.RequestAsync(PipeProtocol.Methods.PasswordSet, new PasswordRequest(),
                IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult);
        }
    }
}
