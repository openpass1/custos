using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Tests;

public sealed partial class HelperWorkspaceTests
{
    // Both SSH peers are fixtures. The two jobs share the real config, history store and destination.
    [Fact]
    public void Local_migration_keeps_the_Bash_job_and_both_dates_restore_without_the_original_agent()
    {
        _workspace = null;
        var scope = SnapshotSessionTests.OfficeSelection();
        var bash = SaveBashJob(scope);
        var original = JsonSerializer.Serialize(bash, ConfigJsonContext.Default.TaskDefinition);
        var history = _files.GetBackupState(bash.Id);
        Assert.NotNull(history.FullRunId);
        var oldArchive = Assert.Single(Directory.GetFiles(Destination, "*.zip"));
        byte[] oldBytes = File.ReadAllBytes(oldArchive);

        var connection = ConfirmSelection(bash.Sources.Single());
        var draft = connection.CreateDraft("Office snapshot");
        Assert.NotEqual(bash.Id, draft.Id);
        Assert.NotEqual(bash.Sources[0].Id, draft.Sources.Single().Id);
        Assert.NotEqual(bash.Sources[0].CredentialId, draft.Sources[0].CredentialId);
        Assert.False(draft.Enabled);
        Assert.Empty(draft.Destinations);
        draft.Destinations.Add(new TaskDestination { Path = Destination });
        var plan = Call(new HelperRequest { Action = "plan", ConnectionId = connection.Id, Task = draft });
        Assert.True(plan.Ok, plan.Error);
        Assert.True(scope.SameAs(plan.Connection!.Scope));
        var saved = Call(new HelperRequest { Action = "save", Confirmation = plan.Confirmation });
        Assert.True(saved.Ok, saved.Error);

        _store.Load();
        _coordinator = Open();
        Assert.Empty(_store.Problems);
        Assert.Equal(2, _store.GetTasks().Count);
        var job = Assert.IsType<TaskDefinition>(_store.GetTask(draft.Id));
        Assert.False(job.Enabled);
        var entry = Entry(job);
        entry.Trigger = RunTriggers.Manual;
        var grant = Assert.IsType<SnapshotGrant>(_coordinator.Authorize(job, entry));
        Assert.True(scope.SameAs(grant.Scope));
        SnapshotSessionTests.SetReplies(_endpoint.Peer, connection.Id, grant);
        _platform.SshOverride = _endpoint;
        _platform.SshKeySeeds[connection.CredentialId] = _store.GetSshKey(connection.CredentialId);
        using var gate = new PauseGate();
        var result = _coordinator.Run(new BackupEngine(_platform, _files, _log), new BackupRequest
        {
            Task = job, RunId = TaskDefinition.NewId(), Trigger = RunTriggers.Manual, StartedAt = _time.Current,
        }, entry, gate, TestContext.Current.CancellationToken);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.True(_files.GetBackupState(job.Id).HasSnapshotHistory);
        Assert.Equal(history, _files.GetBackupState(bash.Id));
        Assert.Equal(original, JsonSerializer.Serialize(_store.GetTask(bash.Id)!, ConfigJsonContext.Default.TaskDefinition));
        Assert.Equal(oldBytes, File.ReadAllBytes(oldArchive));

        // Move only the two archives to a fresh directory. Discover both by folder without a task,
        // credentials, grants, the agent's previous catalog entries or the file history.
        using var recovery = new TempFolder();
        foreach (string archive in Directory.GetFiles(Destination, "*.zip"))
        {
            File.Copy(archive, recovery.Combine(Path.GetFileName(archive)));
        }
        var access = new ArchiveAccess(new TestPlatform().Archives, null);
        var sets = SetCatalog.Scan(recovery.Path, null, access);
        Assert.Equal([bash.Id, job.Id], sets.Select(s => s.Header.TaskId));
        foreach (var set in sets)
        {
            bool old = set.Header.TaskId == bash.Id;
            string folder = recovery.Combine(old ? "bash" : "snapshot");
            var restored = new RestoreEngine(_log).Run(new RestoreRequest
            {
                Sets = sets, Set = set, Access = access, TargetFolder = folder,
            }, TestContext.Current.CancellationToken);
            Assert.True(restored.Status == RunStatuses.Success, restored.ErrorMessage);
            Assert.Equal(3, Directory.GetFiles(folder, "*.tar").Length);
            foreach (string root in scope.Roots)
            {
                using var input = File.OpenRead(Path.Combine(folder, RestoreEngine.TarName(root)));
                using var reader = new TarReader(input);
                Assert.Equal(TarEntryType.Directory, reader.GetNextEntry()!.EntryType);
                var file = reader.GetNextEntry()!;
                Assert.Equal(root[1..] + "/record", file.Name);
                using var text = new StreamReader(file.DataStream!);
                Assert.Equal(old ? "before" : "marker", text.ReadToEnd());
            }
            // Bash exports users and grants separately. Helper 2 only returns the five approved databases.
            string dumps = Path.Combine(folder, "db", scope.Engine);
            Assert.False(File.Exists(Path.Combine(dumps, "other.sql")));
            string accounts = Path.Combine(dumps, "_users.sql");
            Assert.Equal(old, File.Exists(accounts));
            if (old)
            {
                Assert.Equal(FakeLinuxServer.SqlOf(scope.Engine, "_users"), File.ReadAllText(accounts));
            }
            Assert.Equal(old ? 6 : 5, Directory.GetFiles(folder, "*.sql", SearchOption.AllDirectories).Length);
            for (int i = 0; i < scope.Databases.Length; ++i)
            {
                string name = scope.Databases[i];
                byte[] expected = old ? Encoding.UTF8.GetBytes(FakeLinuxServer.SqlOf(scope.Engine, name)) : SnapshotSessionTests.Sql(i);
                string path = Assert.Single(set.Header.Databases, db => db.Name == name).File!;
                Assert.Equal(expected, File.ReadAllBytes(Path.Combine(folder, path)));
            }
        }
    }

    private TaskDefinition SaveBashJob(SnapshotScope scope)
    {
        var server = new FakeLinuxServer { HostKey = _endpoint.Peer.HostKeySha256 };
        server.Roots.Clear();
        server.Roots.AddRange(scope.Roots);
        foreach (string root in scope.Roots)
        {
            server.AddFile(root + "/record", "before", server.Now - 60);
        }
        server.Databases[scope.Engine] = ["other", .. scope.Databases];
        _platform.SshOverride = server;
        var key = _store.CreateSshKey("custos@server.example.org", "custos@office");
        _platform.SshKeySeeds[key.Id] = _store.GetSshKey(key.Id);
        var task = _store.SaveTask(new TaskDefinition
        {
            Name = "Office", Archive = new ArchiveOptions { Format = ArchiveFormats.Zip },
            Destinations = [new TaskDestination { Path = Destination }],
            Sources = [new TaskSource
            {
                Kind = SourceKinds.Ssh, Host = "server.example.org", User = "custos", Port = 22,
                HostKeySha256 = server.HostKey, CredentialId = key.Id, Preset = RemotePresets.Custom,
                Helper = new() { Roots = [.. scope.Roots], Excludes = [.. scope.Excludes], DbEngines = [scope.Engine] },
                Databases = new() { AllDatabases = false, Include = [.. scope.Databases.Select(db => RemoteDatabaseChoice.Key(scope.Engine, db))] },
            }],
        }, null, _actor, _time.Current.AddDays(-1)).Saved;
        using var gate = new PauseGate();
        var result = new BackupEngine(_platform, _files, _log).Run(new BackupRequest
        {
            Task = task, RunId = TaskDefinition.NewId(), Trigger = RunTriggers.Manual, StartedAt = _time.Current.AddDays(-1),
        }, gate, TestContext.Current.CancellationToken);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        return task;
    }

    private HelperConnection ConfirmSelection(TaskSource source)
    {
        var settings = source.Helper!;
        string engine = settings.DbEngines.Single();
        var scope = new SnapshotScope([.. settings.Roots], [.. settings.Excludes], engine, 3306,
            [.. RemoteDatabaseChoice.Names(source.Databases!.Include, engine)]);
        var request = NewConnection();
        request.Host = Assert.IsType<string>(source.Host);
        request.Port = source.Port ?? 22;
        request.Root = scope.Roots[0];
        request.Scope = scope;
        var prepared = Call(request);
        Assert.True(prepared.Ok, prepared.Error);
        var connection = prepared.Connection!;
        _endpoint.Peer.Bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Protocol = 3, GrantId = connection.Id, connection.Root, Mount = "/", FileSystem = "ext4",
            PolicySha256 = Convert.ToHexString(SnapshotSessionTests.TestPolicy), TimeoutSeconds = 1800, Extents = 256,
            Scope = scope, DatabaseIds = scope.Databases.Select((_, i) => new string((char)('a' + i), 64)),
        });
        var probe = Call(new HelperRequest { Action = "probe", ConnectionId = connection.Id });
        Assert.True(probe.Ok, probe.Error);
        Assert.Equal(source.HostKeySha256, probe.HostKeySha256);
        var confirmed = Call(new HelperRequest { Action = "confirm", ConnectionId = connection.Id, HostKeySha256 = probe.HostKeySha256 });
        Assert.True(confirmed.Ok, confirmed.Error);
        return confirmed.Connection!;
    }
}
