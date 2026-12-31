using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

public sealed class SnapshotReviewTests : IDisposable
{
    private readonly TempFolder _temp = new(physicalRoot: true);
    private readonly TestPlatform _platform = new();
    private readonly TestLog _log = new();
    private readonly SnapshotSessionTests.Peer _peer = new();
    private readonly TaskDefinition _task;
    private IFileStateStore _store = new MemoryFileStateStore();
    private int _day;
    private int _seconds = 30;
    private string Root => _task.Destinations[0].Path;
    private string Last => _store.GetBackupState(_task.Id).LastRunId!;

    public SnapshotReviewTests()
    {
        _platform.SshOverride = _peer;
        _platform.SshKeySeeds["key"] = SshKeys.NewSeed();
        _task = new TaskDefinition
        {
            Name = "Review",
            BackupType = BackupTypes.Full,
            Sources = [new TaskSource
            {
                Kind = SourceKinds.Ssh, Host = "server.example.org", Port = 22, User = "custos",
                CredentialId = "key", HostKeySha256 = _peer.HostKeySha256, SnapshotGrantId = Guid.NewGuid().ToString("N"),
            }],
            Archive = new ArchiveOptions { Format = ArchiveFormats.Zip, Level = 1 },
            Destinations = [new TaskDestination { Path = _temp.Combine("sets") }],
            Retention = new RetentionOptions { KeepFull = 1 },
        };
    }

    public void Dispose()
    {
        if (_store is AgentDatabase)
        {
            SqliteConnection.ClearAllPools();
        }
        _temp.Dispose();
    }

    private SnapshotGrant Grant() => SnapshotGrant.Approve(_task, _platform.SshKeySeeds["key"], "/srv", "site",
        SnapshotSessionTests.TestPolicy, 1_000_000, TimeSpan.FromSeconds(_seconds));

    private BackupResult Run(SnapshotReview.Approval? approval = null)
    {
        // The wall clock goes backwards. The local commit order is the only trusted order.
        using var gate = new PauseGate();
        return new BackupEngine(_platform, _store, _log).Run(new BackupRequest
        {
            Task = _task, RunId = TaskDefinition.NewId(), Trigger = RunTriggers.Manual,
            StartedAt = new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero).AddDays(-_day++),
            Snapshot = Grant(), SnapshotApproval = approval, LogEveryFile = true, DebugLogging = true,
        }, gate, TestContext.Current.CancellationToken);
    }

    private void Success(SnapshotReview.Approval? approval = null)
    {
        var result = Run(approval);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.Equal(0, result.DeletedSets);
        Assert.Null(result.SnapshotReview);
    }

    private SnapshotReview Blocked()
    {
        string previous = Last;
        var result = Run();
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(Messages.SnapshotReviewRequired, result.ErrorMessage);
        Assert.Equal(previous, Last);
        return Assert.IsType<SnapshotReview>(result.SnapshotReview);
    }

    private sealed record Item(string Name, string Value, TarEntryType Kind = TarEntryType.RegularFile);

    private void Serve(params Item[] files)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "site/"));
            foreach (var file in files)
            {
                var entry = new UstarTarEntry(file.Kind, "site/" + file.Name)
                {
                    // Same names, sizes and times must not disguise a rewrite.
                    ModificationTime = DateTimeOffset.UnixEpoch,
                };
                using var data = new MemoryStream(Encoding.UTF8.GetBytes(file.Value), writable: false);
                if (file.Kind == TarEntryType.RegularFile)
                {
                    entry.DataStream = data;
                }
                else if (file.Kind == TarEntryType.SymbolicLink)
                {
                    entry.LinkName = file.Value;
                }
                writer.WriteEntry(entry);
            }
        }
        byte[] bytes = tar.ToArray();
        // Two distinct Linux bytes with the same replacement character in the UI.
        for (int i = 0; i < bytes.Length; i += 512)
        {
            var block = bytes.AsSpan(i, 512);
            if (block[156] != (byte)'2' || !block.Contains((byte)'~'))
            {
                continue;
            }
            block.Replace((byte)'~', (byte)0xfd);
            block.Replace((byte)'^', (byte)0xfe);
            block.Slice(148, 8).Fill((byte)' ');
            string checksum = Convert.ToString(block.ToArray().Sum(b => (int)b), 8).PadLeft(6, '0') + "\0 ";
            Encoding.ASCII.GetBytes(checksum, block[148..]);
        }
        _peer.Bytes = SnapshotSessionTests.FrameTar(_task.Sources[0].SnapshotGrantId!, bytes);
    }

    private void Site(string version) => Serve(new("a", version), new("b", version), new("c", version), new("stable", "ok"));

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.None)]
    public void Review_is_required_on_every_retry_until_the_exact_rewrite_is_approved(string format)
    {
        _task.Archive.Format = format;
        Site("v1");
        Success();
        Site("v2");
        var first = Blocked();
        var retry = Blocked();
        Assert.Equal(3, retry.Differences.Count);
        Assert.All(retry.Differences, item => Assert.NotEqual(item.Before!.Content, item.After!.Content));
        Assert.Equal(retry.PreviousBytes, retry.CurrentBytes);
        Assert.Single(Directory.EnumerateFileSystemEntries(Root));

        var decision = first.Approve();
        Assert.Throws<InvalidOperationException>(() => first.Approve());
        Serve(new("stable", "ok"), new("c", "v2"), new("b", "v2"), new("a", "v2"));
        Success(decision);
        Assert.Equal(Messages.SnapshotReviewChanged, Run(decision).ErrorMessage);
        Assert.Equal(2, Directory.EnumerateFileSystemEntries(Root).Count());
    }

    [Theory]
    [InlineData("content")]
    [InlineData("new-name")]
    [InlineData("prior")]
    [InlineData("key")]
    [InlineData("destination")]
    [InlineData("task")]
    [InlineData("timeout")]
    public void Even_one_change_outside_the_approved_difference_invalidates_the_decision(string edit)
    {
        Site("v1");
        Success();
        Site("v2");
        var decision = Blocked().Approve();
        switch (edit)
        {
            case "content": Site("v3"); break;
            case "new-name": Serve(new("a", "v2"), new("b", "v2"), new("c", "v2"), new("Stable", "ok")); break;
            case "prior":
                Site("v1");
                Success();
                Site("v2");
                break;
            case "key": _platform.SshKeySeeds["key"] = SshKeys.NewSeed(); break;
            case "destination": _task.Destinations[0].Id = TaskDefinition.NewId(); break;
            case "task": _task.Comment = "edited"; break;
            case "timeout": _seconds++; break;
        }
        string prior = Last;
        Assert.Equal(Messages.SnapshotReviewChanged, Run(decision).ErrorMessage);
        Assert.Equal(prior, Last);
        Site("v2");
        Assert.Equal(Messages.SnapshotReviewChanged, Run(decision).ErrorMessage);
        Assert.Equal(prior, Last);
    }

    [Fact]
    public void A_small_edit_is_normal_but_a_rollback_is_detected_after_reopening_the_local_database()
    {
        string path = _temp.Combine("db", "agent.db");
        _store = new AgentDatabase(path);
        Serve(new Item("entry", "01"));
        Success();
        _store = new AgentDatabase(path);
        Serve(new Item("entry", "02"));
        Success();
        _store = new AgentDatabase(path);
        Assert.Equal(2, _store.LoadFileState(_task.Id, baseFull: false).Count);
        Serve(new Item("entry", "01"));
        var review = Blocked();
        Assert.True(review.Rollback);
        _store = new AgentDatabase(path);
        Success(review.Approve());
        Success();
    }

    [Fact]
    public void Compaction_keeps_the_last_receipt_and_detects_a_rollback_beyond_the_rotation_window()
    {
        Serve(new Item("entry", "01"));
        Success();
        Serve(new Item("entry", "02"));
        Success();
        var state = _store.GetBackupState(_task.Id);
        var rows = _store.LoadFileState(_task.Id, baseFull: false);
        // Fill the intervening history directly instead of starting thousands of isolated readers.
        string original = rows.Single(p => p.Value.Size == 1).Key;
        string latest = rows.Single(p => p.Value.Size == 2).Key;
        string latestId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Last)));
        for (int i = 2; i < BackupEngine.MaxSnapshotReceipts; i++)
        {
            string syntheticId = Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(i)));
            rows.Add(latest.Replace(latestId, syntheticId, StringComparison.Ordinal), new FileStamp(i, 0));
        }
        rows[latest] = new FileStamp(BackupEngine.MaxSnapshotReceipts, 0);
        _store.CommitRun(_task.Id, new CommittedRun(Last, BackupTypes.Full, state.FullSetName, state.FullAt!.Value), rows);
        Serve(new Item("entry", "03"));
        Success();
        Assert.DoesNotContain(original, _store.LoadFileState(_task.Id, baseFull: false).Keys);
        Serve(new Item("entry", "01"));
        Assert.True(Blocked().Rollback);
    }

    [Fact]
    public void New_names_cannot_mask_deleted_files_and_approval_cannot_override_an_empty_root()
    {
        Site("v1");
        Success();
        Serve([new Item("stable", "ok"), .. Enumerable.Range(0, 40).Select(i => new Item($"added-{i}", "v1"))]);
        var review = Blocked();
        Assert.Equal(3, review.Differences.Count(d => d.After is null));
        Assert.Equal(40, review.Differences.Count(d => d.Before is null));
        Serve();
        Assert.Equal(RunStatuses.Error, Run(review.Approve()).Status);
        Assert.Single(Directory.EnumerateFiles(Root, "*.zip"));
    }

    [Fact]
    public void Even_one_replaced_type_or_raw_link_target_is_reviewed_without_printing_the_name()
    {
        Serve(new("safe", "ok"), new("private-name", "data"));
        Success();
        Serve(new("safe", "ok"), new("private-name", "target", TarEntryType.SymbolicLink));
        var changed = Assert.Single(Blocked().Differences);
        Assert.Equal('f', changed.Before!.Kind);
        Assert.Equal('l', changed.After!.Kind);
        Assert.DoesNotContain(_log.Lines, line => line.Message.Contains("private-name", StringComparison.Ordinal));

        Serve(new("safe", "ok"), new("~", "~", TarEntryType.SymbolicLink));
        Success();
        Serve(new("safe", "ok"), new("~", "^", TarEntryType.SymbolicLink));
        changed = Assert.Single(Blocked().Differences);
        Assert.Equal(0xfd, RemotePath.FromKey(changed.PathKey)[^1]);
        Assert.Equal(0xfd, Assert.Single(RemotePath.FromKey(changed.Before!.LinkKey!)));
        Assert.Equal(0xfe, Assert.Single(RemotePath.FromKey(changed.After!.LinkKey!)));
    }

    [Fact]
    public void A_missing_or_legacy_local_baseline_is_not_a_new_first_run()
    {
        Site("v1");
        Success();
        string last = Last;
        _store.CommitRun(_task.Id, new CommittedRun(last, BackupTypes.Full, "old", DateTimeOffset.UtcNow), []);
        Assert.Equal(Messages.SnapshotHistory, Run().ErrorMessage);
        _store = new MemoryFileStateStore();
        Assert.Equal(Messages.SnapshotMissingReceipt, Run().ErrorMessage);
        Assert.Single(Directory.EnumerateFiles(Root, "*.zip"));
    }

    [Fact]
    public void A_rewritten_manifest_cannot_redefine_the_previous_tree()
    {
        _task.Archive.Format = ArchiveFormats.None;
        Site("v1");
        Success();
        string path = Assert.Single(Directory.EnumerateFiles(Root, SetManifest.FileName, SearchOption.AllDirectories));
        string old = File.ReadAllText(path);
        string changed = old.Replace(SetManifest.ToHex(SHA256.HashData("v1"u8)), SetManifest.ToHex(SHA256.HashData("v2"u8)), StringComparison.Ordinal);
        Assert.NotEqual(old, changed);
        File.WriteAllText(path, changed);
        Site("v2");
        Assert.Equal(Messages.SnapshotHistory, Run().ErrorMessage);
        Assert.Single(Directory.EnumerateDirectories(Root));
    }

    [Fact]
    public void Replacing_the_source_and_destination_cannot_convert_snapshot_history_to_standard_retention()
    {
        string path = _temp.Combine("db", "agent.db");
        _store = new AgentDatabase(path);
        Site("v1");
        Success();
        _store = new AgentDatabase(path);
        string id = Last;
        string folder = Root;
        string previous = Assert.Single(Directory.EnumerateFiles(Root, "*.zip"));
        byte[] expected = SHA256.HashData(File.ReadAllBytes(previous));
        string local = Directory.CreateDirectory(_temp.Combine("other-source")).FullName;
        File.WriteAllText(Path.Combine(local, "example"), "sample");
        _task.Sources = [new TaskSource { Path = local }];
        _task.Destinations[0].Path = _temp.Combine("other-target");
        var request = new BackupRequest
        {
            Task = _task, RunId = TaskDefinition.NewId(), Trigger = RunTriggers.Manual, StartedAt = DateTimeOffset.UtcNow,
        };
        using var gate = new PauseGate();
        BackupResult Local() => new BackupEngine(_platform, _store, _log).Run(request, gate, TestContext.Current.CancellationToken);
        Assert.Equal(Messages.SnapshotRequired, Local().ErrorMessage);
        Assert.Equal(id, Last);
        SqliteConnection.ClearAllPools();
        _store = new MemoryFileStateStore();
        _task.Destinations[0].Path = folder;
        Assert.Equal(Messages.SnapshotRequired, Local().ErrorMessage);
        Assert.Equal(expected, SHA256.HashData(File.ReadAllBytes(previous)));
        Assert.Single(Directory.EnumerateFiles(folder, "*.zip"));
    }

    [Fact]
    public void Rotation_is_an_independent_local_plan_only_for_chosen_unprotected_verified_ZIPs()
    {
        Site("v1");
        var ids = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            Success();
            ids.Add(Last);
        }
        int connections = _peer.Connections;
        var engine = new BackupEngine(_platform, _store, _log);
        var grant = Grant();
        var token = TestContext.Current.CancellationToken;
        Assert.Empty(engine.PlanSnapshotRotation(_task, grant, [], [], token));
        Assert.Empty(engine.PlanSnapshotRotation(_task, grant,
            Enumerable.Repeat(ids[0], BackupEngine.MaxRotationSelections + 1).ToList(), [], token));
        var only = Assert.Single(engine.PlanSnapshotRotation(_task, grant, [ids[0], ids[1], ids[3], ids[4]], [ids[1]], token));
        Assert.Equal(ids[0], only.RunId);
        Assert.Equal(5, Directory.EnumerateFiles(Root, "*.zip").Count());

        _task.Comment = "new settings";
        Assert.Throws<BackupException>(() => engine.PlanSnapshotRotation(_task, grant, ids, [], token));
        Assert.Empty(engine.PlanSnapshotRotation(_task, Grant(), ids, [], token));
        _task.Comment = "";
        var latest = SetCatalog.Scan(Root, _task.Id, new ArchiveAccess(_platform.Archives, null)).Single(s => s.Header.RunId == Last);
        File.WriteAllBytes(latest.Location, "invalid"u8.ToArray());
        Assert.Empty(engine.PlanSnapshotRotation(_task, grant, ids, [], token));
        Assert.Equal(connections, _peer.Connections);
    }
}
