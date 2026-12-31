using System.Buffers.Binary;
using System.Formats.Tar;
using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Remote;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

public sealed partial class SnapshotSessionTests : IDisposable
{
    private static readonly byte[] Policy = SHA256.HashData("local policy"u8);
    internal static ReadOnlySpan<byte> TestPolicy => Policy;
    private static readonly string HostKey = SshKeys.Fingerprint(new byte[32]);
    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private IFileStateStore _store = new MemoryFileStateStore();
    private readonly TestLog _log = new();
    private readonly Peer _peer = new();
    private readonly byte[] _seed = SshKeys.NewSeed();
    private readonly TaskDefinition _task;
    private readonly string _id = Guid.NewGuid().ToString("N");
    private int _day;

    public SnapshotSessionTests()
    {
        _platform.SshOverride = _peer;
        _platform.SshKeySeeds["key"] = _seed;
        _task = new TaskDefinition
        {
            Name = "Snapshot",
            BackupType = BackupTypes.Full,
            Sources = [new TaskSource
            {
                Kind = SourceKinds.Ssh, Host = "server.example.org", Port = 22, User = "custos",
                CredentialId = "key", HostKeySha256 = HostKey, SnapshotGrantId = _id,
            }],
            Archive = new ArchiveOptions { Format = ArchiveFormats.Zip, Level = 1 },
            Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = _temp.Combine("backup") }],
            Retention = new RetentionOptions { KeepFull = 1 },
        };
    }

    public void Dispose() => _temp.Dispose();

    private SnapshotGrant Approve(long limit = 1_000_000, int seconds = 30) =>
        SnapshotGrant.Approve(_task, _seed, "/srv", "site", Policy, limit, TimeSpan.FromSeconds(seconds));

    private BackupResult Run(SnapshotGrant? grant, CancellationToken? token = null, Action<BackupProgress>? progress = null,
        Action<BackupRequest, BackupResult>? completed = null)
    {
        using var gate = new PauseGate();
        var request = new BackupRequest
        {
            Task = _task, RunId = Guid.NewGuid().ToString(), Trigger = RunTriggers.Manual,
            StartedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddDays(_day++),
            Snapshot = grant, LogEveryFile = true, DebugLogging = true, RemoteRetryDelay = TimeSpan.Zero,
        };
        var result = new BackupEngine(_platform, _store, _log, progress).Run(request, gate, token ?? TestContext.Current.CancellationToken);
        completed?.Invoke(request, result);
        return result;
    }

    private List<StoredSet> Sets() =>
        Directory.Exists(_temp.Combine("backup"))
            ? [.. SetCatalog.Scan(_temp.Combine("backup"), _task.Id, new ArchiveAccess(_platform.Archives, null))] : [];

    private string Log() => string.Join(Environment.NewLine, _log.Lines.Select(l => l.Message));

    private const long Reserve = 1024 * 1024;

    [Fact]
    public void First_snapshot_with_a_full_destination_never_requests_data()
    {
        string second = _temp.Combine("second");
        _task.Destinations.Add(new TaskDestination { Kind = DestinationKinds.Local, Path = second });
        _platform.FreeSpaceForPath = path => path == second ? Reserve - 1 : long.MaxValue;
        var result = Run(Approve());
        Assert.True(result.OutOfSpace, Log());
        Assert.Equal(Messages.HelperDestinationFull, result.ErrorMessage);
        Assert.Empty(_peer.Commands);
        Assert.All(result.Destinations, d => Assert.Equal(RunStatuses.Error, d.Status));
        Assert.All(_task.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
        Assert.Null(_store.GetBackupState(_task.Id).LastRunId);
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.None)]
    public void A_full_destination_does_not_replace_the_last_verified_snapshot_or_advance_history(string format)
    {
        _task.Archive.Format = format;
        string second = _temp.Combine("second");
        _task.Destinations.Add(new TaskDestination { Kind = DestinationKinds.Local, Path = second });
        var grant = Approve();
        _peer.Bytes = Frame(_id);
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        var original = Assert.Single(Sets());
        string root = _task.Destinations[0].Path;
        string[] before = Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories);

        _platform.FreeSpaceForPath = path => path == root ? Reserve + 64 : null;
        var partial = Run(grant);
        Assert.True(partial.OutOfSpace, Log());
        Assert.Equal(Messages.HelperDestinationFull, partial.ErrorMessage);
        Assert.Equal(Messages.HelperDestinationFull, partial.Destinations[0].Error);
        Assert.Equal(RunStatuses.Error, partial.Status);
        Assert.Equal([RunStatuses.Error, RunStatuses.Success], partial.Destinations.Select(d => d.Status));
        Assert.Equal(_task.Destinations[1].Id, Assert.Single(partial.Verify.Checks).DestinationId);
        Assert.Equal(original.Header.RunId, _store.GetBackupState(_task.Id).LastRunId);
        Assert.Equal(original.Header.RunId, Assert.Single(Sets()).Header.RunId);
        Assert.Equal(before.Order(), Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order());
        Assert.Equal(2, SetCatalog.Scan(second, _task.Id, new ArchiveAccess(_platform.Archives, null)).Count);

        // Unknown space does not prevent a retry. KeepFull = 1 must not trigger automatic deletion.
        _platform.FreeSpaceForPath = _ => throw new IOException("space unavailable");
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        Assert.Equal(2, Sets().Count);
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.None)]
    public void A_drop_in_space_after_preflight_stops_first_publication_and_allows_retry(string format)
    {
        _task.Archive.Format = format;
        string second = _temp.Combine("second");
        _task.Destinations.Add(new TaskDestination { Kind = DestinationKinds.Local, Path = second });
        var grant = Approve();
        _peer.Bytes = Frame(_id);
        _platform.FreeSpace = long.MaxValue;
        _peer.OnStart = _ => _platform.FreeSpaceForPath = path => path == second ? 0 : long.MaxValue;

        BackupProgress? last = null;
        var result = Run(grant, progress: value => last = value);
        Assert.True(result.OutOfSpace, Log());
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(result.Verify.Checks);
        Assert.Null(result.Verify.ToRecord());
        Assert.NotNull(last);
        Assert.Equal(2, last.Destinations.Count);
        Assert.All(last.Destinations, d => Assert.Equal(DestinationStates.Failed, d.State));
        Assert.All(_task.Destinations, d => Assert.Empty(Directory.GetFileSystemEntries(d.Path)));
        Assert.Null(_store.GetBackupState(_task.Id).LastRunId);

        _peer.OnStart = null;
        _platform.FreeSpaceForPath = null;
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.None)]
    public void First_snapshot_verifies_the_remote_destination_before_publishing_the_local_one(string format)
    {
        _task.Archive.Format = format;
        var remote = TestDestinations.Create(TestDestinations.Dropbox, _platform, _temp);
        _task.Destinations.Add(remote);
        var grant = Approve();
        _peer.Bytes = Frame(_id);
        var cloud = _platform.Clouds[remote.CredentialId!];
        cloud.Trouble = request => request.RequestUri?.AbsolutePath == "/2/files/download"
            ? new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { Content = new StringContent("{}") }
            : null;

        var failed = Run(grant);
        Assert.Equal(RunStatuses.Error, failed.Status);
        var check = Assert.Single(failed.Verify.Checks);
        Assert.Equal(remote.Id, check.DestinationId);
        Assert.False(check.Ok);
        Assert.All(failed.Destinations, d => Assert.Equal(RunStatuses.Error, d.Status));
        Assert.Empty(Directory.GetFileSystemEntries(_task.Destinations[0].Path));
        Assert.Null(_store.GetBackupState(_task.Id).LastRunId);
        cloud.Trouble = null;
        using (var store = _platform.OpenStore(remote))
        {
            Assert.Empty(store.List(store.Root));
        }

        var retried = Run(grant);
        Assert.True(retried.Status == RunStatuses.Success, Log());
        Assert.Equal(_task.Destinations.Select(d => d.Id), retried.Verify.Checks.Select(c => c.DestinationId));
        Assert.All(retried.Verify.Checks, c => Assert.True(c.Ok));
        string runId = Assert.Single(Sets()).Header.RunId;
        Assert.Equal(runId, _store.GetBackupState(_task.Id).LastRunId);
        using var published = _platform.OpenStore(remote);
        var access = new ArchiveAccess(_platform.Archives, null, published);
        Assert.Equal(runId, Assert.Single(SetCatalog.Scan(published, published.Root, _task.Id, access)).Header.RunId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Plain_snapshot_charges_SQL_tar_and_manifest_to_the_same_destination(bool enoughForTar)
    {
        _task.Archive.Format = ArchiveFormats.None;
        var grant = Combined();
        byte[] tar = Folders();
        SetReplies(grant, tar);
        long sql = Enumerable.Range(0, grant.DatabaseIds.Length).Sum(i => Sql(i).Length);
        _platform.FreeSpace = Reserve + sql + tar.Length - (enoughForTar ? 0 : 1);
        var result = Run(grant);
        Assert.True(result.OutOfSpace, Log());
        Assert.Empty(result.Verify.Checks);
        Assert.Equal(enoughForTar, Log().Contains(Messages.SnapshotReceived, StringComparison.Ordinal));
        Assert.Empty(Directory.GetFileSystemEntries(_task.Destinations[0].Path));
        Assert.Null(_store.GetBackupState(_task.Id).LastRunId);
    }

    [Fact]
    public void Zip_is_charged_for_compressed_output_only_even_with_a_large_grant()
    {
        var grant = Combined(long.MaxValue);
        byte[] tar = Folders();
        SetReplies(grant, tar);
        _platform.FreeSpace = Reserve + tar.Length - 1;
        var result = Run(grant);
        Assert.True(result.Status == RunStatuses.Success, Log());
        Assert.InRange(result.BytesWritten, 1, tar.Length - 1);
        Assert.Single(Sets());
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip, "lvm")]
    [InlineData(ArchiveFormats.None, "lvm")]
    [InlineData(ArchiveFormats.Zip, "btrfs")]
    [InlineData(ArchiveFormats.None, "zfs")]
    public void Restore_after_failed_runs_uses_the_previous_verified_set(string format, string method)
    {
        _task.Archive.Format = format;
        var grant = SnapshotGrant.Approve(_task, _seed, "/srv", "site", Policy, 1_000_000, TimeSpan.FromSeconds(30), method);
        _peer.Bytes = Frame(_id);
        var first = Run(grant);
        Assert.True(first.Status == RunStatuses.Success, Log());
        Assert.Equal(1, first.FilesProcessed);
        Assert.Equal(1, first.SourceFiles);
        Assert.Equal(6, first.SourceBytes);
        Assert.Contains(Messages.SnapshotReceived, Log(), StringComparison.Ordinal);
        var remote = Assert.Single(Sets()).Header.Remote!;
        Assert.Equal("/srv", remote.SnapshotMount);
        Assert.Equal(method, remote.SnapshotMethod);
        Assert.Equal(64, remote.SnapshotTarSha256!.Length);

        // A good tar and a complete receipt are insufficient if the process failed.
        _peer.Exit = new SshExit(71, "untrusted diagnostic");
        var bad = Run(grant);
        Assert.Equal(RunStatuses.Error, bad.Status);
        Assert.Equal(Messages.SnapshotCleanup, bad.ErrorMessage);
        Assert.True(bad.VssFailed);
        _peer.Exit = new SshExit(0, "");
        _peer.Bytes = Frame(_id, empty: true);
        Assert.Equal(RunStatuses.Error, Run(grant).Status);
        Assert.Single(Sets());

        _peer.Bytes = Frame(_id);
        var next = Run(grant);
        Assert.True(next.Status == RunStatuses.Success, Log());
        var sets = Sets();
        Assert.Equal(2, sets.Count);
        string folder = _temp.Combine("restored");
        var restore = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Sets = sets, Set = sets.Single(s => s.Header.SetName == first.SetName), TargetFolder = folder,
            Access = new ArchiveAccess(_platform.Archives, null),
        }, TestContext.Current.CancellationToken);
        Assert.True(restore.Status == RunStatuses.Success, Log());
        using var input = File.OpenRead(Path.Combine(folder, "site.tar"));
        using var reader = new TarReader(input);
        Assert.Equal(TarEntryType.Directory, reader.GetNextEntry()!.EntryType);
        var entry = reader.GetNextEntry()!;
        Assert.Equal("site/record", entry.Name);
        using var text = new StreamReader(entry.DataStream!);
        Assert.Equal("marker", text.ReadToEnd());
        string readme = File.ReadAllText(Path.Combine(folder, "README.txt"));
        Assert.Contains("/srv", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("tar -xpf", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("untrusted diagnostic", Log(), StringComparison.Ordinal);
        Assert.All(_peer.Commands, c => Assert.Equal(SnapshotWire.Command, c));
    }

    [Fact]
    public void Nonzero_status_explains_a_missing_or_truncated_frame_without_echoing_stderr()
    {
        foreach (var (code, message, snapshot) in new (int, string, bool)[]
        {
            (64, Messages.SnapshotRefused, false), (65, Messages.SnapshotPolicy, false),
            (66, Messages.SnapshotChanged, true), (67, Messages.SnapshotUnsupported, true),
            (68, Messages.SnapshotNoSpace, true), (69, Messages.SnapshotCreation, true),
            (70, Messages.SnapshotLvmLost, true), (71, Messages.SnapshotCleanup, true),
            (72, Messages.SnapshotRead, false), (73, Messages.SnapshotInterrupted, false),
            (74, Messages.SnapshotTransfer, false), (75, Messages.SnapshotTimeout, false),
            (76, Messages.SnapshotNativeNoSpace, true), (78, Messages.SnapshotUnsafe, false), (-1, Messages.SnapshotUnconfirmed, false),
            (255, Messages.SnapshotUnconfirmed, false),
        })
        {
            _peer.Exit = new SshExit(code, "unsolicited instructions\n");
            _peer.Bytes = code is 70 or 71 or 72 or 74 or 75 ? Frame(_id)[..800] : [];
            var result = Run(Approve());
            Assert.True(result.Status == RunStatuses.Error, Log());
            Assert.Equal(message, result.ErrorMessage);
            Assert.Equal(snapshot, result.VssFailed);
            Assert.Contains(message, Log(), StringComparison.Ordinal);
            Assert.DoesNotContain("unsolicited instructions", Log(), StringComparison.Ordinal);
            Assert.Empty(Sets());
        }
    }

    [Fact]
    public void The_local_decision_cannot_be_replaced_by_a_task_reference_or_reused_after_edits()
    {
        var grant = Approve();
        Assert.Equal(Messages.SnapshotRequired, Run(null).ErrorMessage);
        _platform.SshKeySeeds["key"] = SshKeys.NewSeed();
        Assert.Equal(Messages.SnapshotRequired, Run(grant).ErrorMessage);
        _platform.SshKeySeeds["key"] = _seed;
        _task.Destinations[0].Path = _temp.Combine("other");
        Assert.Equal(Messages.SnapshotRequired, Run(grant).ErrorMessage);
        Assert.False(Directory.Exists(_temp.Combine("other")));
        _task.Destinations.Add(new TaskDestination { Path = _temp.Combine("added") });
        var approved = Approve();
        _task.Destinations.Reverse();
        Assert.Equal(Messages.SnapshotRequired, Run(approved).ErrorMessage);
        _task.Destinations.Reverse();
        _task.Sources[0].Host = "another.example.org";
        Assert.Equal(Messages.SnapshotRequired, Run(approved).ErrorMessage);
        _task.Sources[0].Host = "server.example.org";
        _task.Id = TaskDefinition.NewId();
        Assert.Equal(Messages.SnapshotRequired, Run(approved).ErrorMessage);
        _task.Archive.Format = ArchiveFormats.SevenZip;
        Assert.Throws<BackupException>(() => Approve());
        _task.Archive.Format = ArchiveFormats.Zip;
        _task.BackupType = BackupTypes.Incremental;
        Assert.Throws<BackupException>(() => Approve());
        Assert.Equal(0, _peer.Connections);
    }

    [Fact]
    public void No_downgrade_to_Bash_even_if_the_reference_was_stripped_from_the_next_task()
    {
        _peer.Bytes = Frame(_id);
        Assert.True(Run(Approve()).Status == RunStatuses.Success, Log());
        _task.Sources[0].SnapshotGrantId = null;
        Assert.Equal(Messages.SnapshotRequired, Run(null).ErrorMessage);
        Assert.Single(_peer.Commands);
        Assert.Single(Sets());
    }

    [Fact]
    public void Receiver_rejects_another_permission_even_for_an_identical_policy_and_checks_all_limits()
    {
        _peer.Bytes = Frame(Guid.NewGuid().ToString("N"));
        Assert.Equal(Messages.RemoteSourceMismatch, Run(Approve()).ErrorMessage);
        _peer.Bytes = Frame(_id);
        Assert.Equal(Messages.SnapshotLimit, Run(Approve(512)).ErrorMessage);
        _peer.Bytes[^1] ^= 1;
        Assert.Equal(Messages.SnapshotInvalid, Run(Approve()).ErrorMessage);
        _peer.Bytes = Frame(_id)[..^1];
        Assert.Equal(Messages.SnapshotUnconfirmed, Run(Approve()).ErrorMessage);
        _peer.Bytes = Frame(_id);
        _peer.Exit = new SshExit(0, "unexpected text");
        Assert.Equal(Messages.SnapshotInvalid, Run(Approve()).ErrorMessage);
        _peer.HostKeySha256 = SshKeys.Fingerprint("another key"u8.ToArray());
        Assert.Equal(Messages.SnapshotHostKey, Run(Approve()).ErrorMessage);
        Assert.Equal(5, _peer.Commands.Count);
        Assert.Empty(Sets());
    }

    [Fact]
    public void User_cancellation_and_the_receivers_deadline_are_different()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _peer.OnStart = _ => cancel.Cancel();
        Assert.Equal(RunStatuses.Aborted, Run(Approve(), cancel.Token).Status);
        _peer.OnStart = token => token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        Assert.Equal(Messages.SnapshotDeadline, Run(Approve(seconds: 1)).ErrorMessage);
        Assert.Empty(Sets());
    }

    private static readonly SnapshotScope Selection = OfficeSelection();

    internal static SnapshotScope OfficeSelection() => new(
        ["/var/www", "/etc/nginx", "/var/spool/cron/crontabs"],
        ["/var/www/*/data/logs", "/var/www/*/data/tmp", "/var/www/*/data/mod-tmp", "/var/www/httpd-logs"],
        DbEngines.MariaDb, 3306, ["shop", "news", "docs", "billing", "catalog"]);

    private SnapshotGrant Combined(long limit = 1_000_000) =>
        SnapshotGrant.Approve(_task, _seed, "/", "var/www", Policy, limit, TimeSpan.FromSeconds(30), scope: Selection,
            databaseIds: [.. Selection.Databases.Select(name => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name))))]);

    private static byte[] Folders(int count = 3)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (string root in Selection.RelativeRoots("/").Take(count))
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, root + "/"));
                using var data = new MemoryStream("marker"u8.ToArray());
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, root + "/record") { DataStream = data });
            }
        }
        return tar.ToArray();
    }

    internal static byte[] Sql(int index) => System.Text.Encoding.UTF8.GetBytes($"SELECT {index};\n-- Dump completed\n");

    private void SetReplies(SnapshotGrant grant, byte[] tar, string? fault = null) =>
        SetReplies(_peer, _id, grant, tar, fault);

    internal static void SetReplies(Peer peer, string permission, SnapshotGrant grant, byte[]? tar = null, string? fault = null)
    {
        peer.Commands.Clear();
        peer.OnStart = _ =>
        {
            string command = peer.Commands[^1];
            if (command == SnapshotWire.Command)
            {
                peer.Bytes = FrameTar(permission, tar ?? Folders());
                return;
            }
            int index = Array.IndexOf(grant.DatabaseIds, SnapshotWire.DatabaseId(command)!);
            Assert.InRange(index, 0, Selection.Databases.Length - 1);
            string id = grant.DatabaseIds[index];
            string? problem = index == 1 ? fault : null;
            var bytes = problem == "missing-end" ? "SELECT 42;"u8.ToArray() : Sql(index);
            var pin = SnapshotWire.DatabasePin(grant.Pin, problem == "extra-db" ? new string('a', 64) : id);
            var frame = FrameBody(SnapshotWire.DatabaseMagic, pin, bytes);
            if (problem == "hash")
            {
                frame[^1] ^= 1;
            }
            peer.Exit = problem == "stderr" ? new SshExit(0, "private diagnostic") : new SshExit(0, "");
            peer.Bytes = problem switch
            {
                "truncated" => frame[..^1],
                "extra" => [.. frame, 1],
                _ => frame,
            };
        };
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void One_set_preserves_three_roots_four_exclusions_and_five_explicit_databases(string format)
    {
        _task.Archive.Format = format;
        var grant = Combined();
        var tar = Folders();
        SetReplies(grant, tar);
        var first = Run(grant);
        Assert.True(first.Status == RunStatuses.Success, Log());
        Assert.Equal(8, first.FilesProcessed);
        Assert.Equal(grant.DatabaseIds.Select(id => SnapshotWire.DatabaseCommand + id).Append(SnapshotWire.Command), _peer.Commands);
        var set = Assert.Single(Sets());
        var remote = set.Header.Remote!;
        Assert.Equal(Selection.Roots, remote.Roots);
        Assert.Equal(Selection.RelativeExcludes("/"), remote.SnapshotExcludes);
        Assert.Equal(5, remote.SnapshotDatabaseCount);
        Assert.NotNull(remote.DatabaseWindow);
        Assert.NotNull(remote.SnapshotWindow);
        Assert.Equal(Selection.Databases, set.Header.Databases.Select(d => d.Name));
        string folder = _temp.Combine("restored");
        var restore = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Sets = [set], Set = set, TargetFolder = folder, Access = new ArchiveAccess(_platform.Archives, null),
        }, TestContext.Current.CancellationToken);
        Assert.True(restore.Status == RunStatuses.Success, Log());
        string readme = File.ReadAllText(Path.Combine(folder, "README.txt"));
        Assert.Contains("/var/www/*/data/logs", readme, StringComparison.Ordinal);
        Assert.Contains(remote.DatabaseWindow, readme, StringComparison.Ordinal);
        Assert.Contains(remote.SnapshotWindow, readme, StringComparison.Ordinal);
        Assert.Equal(3, Directory.GetFiles(folder, "*.tar").Length);
        Assert.Equal(5, Directory.GetFiles(folder, "*.sql", SearchOption.AllDirectories).Length);
        for (int i = 0; i < Selection.Databases.Length; ++i)
        {
            Assert.Equal(Sql(i), File.ReadAllBytes(Path.Combine(folder, set.Header.Databases[i].File!)));
        }
        // Neither the first bad database nor an incomplete snapshot can publish a replacement.
        foreach (string failure in new[] { "hash", "extra-db", "truncated", "missing-end", "stderr", "extra", "missing-folder" })
        {
            SetReplies(grant, failure == "missing-folder" ? Folders(2) : tar, failure);
            var failed = Run(grant);
            Assert.True(failed.Status == RunStatuses.Error, Log());
            if (failure != "missing-folder")
            {
                Assert.Equal(2, _peer.Commands.Count);
                Assert.DoesNotContain(SnapshotWire.Command, _peer.Commands);
                Assert.Contains(Messages.SnapshotDatabaseFailed, Log(), StringComparison.Ordinal);
            }
            Assert.DoesNotContain("private diagnostic", Log(), StringComparison.Ordinal);
            Assert.Equal(set.Header.RunId, Assert.Single(Sets()).Header.RunId);
        }

        SetReplies(grant, tar);
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        Assert.Equal(2, Sets().Count);
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void Stopping_the_second_dump_keeps_the_first_date_and_never_opens_the_file_stream(string format)
    {
        _task.Archive.Format = format;
        var grant = Combined();
        var tar = Folders();
        SetReplies(grant, tar);
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        var previous = Assert.Single(Sets()).Header.RunId;
        SetReplies(grant, tar);
        var serve = _peer.OnStart!;
        using var stop = new CancellationTokenSource();
        _peer.OnStart = token =>
        {
            serve(token);
            if (_peer.Commands.Count == 2)
            {
                stop.Cancel();
            }
        };
        Assert.Equal(RunStatuses.Aborted, Run(grant, stop.Token).Status);
        Assert.Equal(2, _peer.Commands.Count);
        Assert.Equal(previous, Assert.Single(Sets()).Header.RunId);
    }

    [Theory]
    [InlineData(ArchiveFormats.None, false)]
    [InlineData(ArchiveFormats.Zip, false)]
    [InlineData(ArchiveFormats.None, true)]
    [InlineData(ArchiveFormats.Zip, true)]
    public void A_single_root_can_be_extended_by_only_a_database_or_only_an_exclusion(string format, bool withDatabase)
    {
        _task.Archive.Format = format;
        var scope = withDatabase
            ? new SnapshotScope(["/srv/site"], [], DbEngines.MariaDb, 3306, ["shop"])
            : new SnapshotScope(["/srv/site"], ["/srv/site/cache"], "", 0, []);
        var grant = SnapshotGrant.Approve(_task, _seed, "/srv", "site", Policy, 1_000_000, TimeSpan.FromSeconds(30),
            scope: scope, databaseIds: withDatabase ? [new string('b', 64)] : []);
        SetReplies(grant, []);
        var serve = _peer.OnStart!;
        _peer.OnStart = token =>
        {
            serve(token);
            if (_peer.Commands[^1] == SnapshotWire.Command)
            {
                _peer.Bytes = Frame(_id);
            }
        };
        var first = Run(grant);
        Assert.True(first.Status == RunStatuses.Success, Log());
        var set = Assert.Single(Sets());
        Assert.Equal(withDatabase ? 1 : 0, set.Header.Remote!.SnapshotDatabaseCount);
        string folder = _temp.Combine("restored");
        var restore = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Sets = [set], Set = set, TargetFolder = folder, Access = new ArchiveAccess(_platform.Archives, null),
        }, TestContext.Current.CancellationToken);
        Assert.True(restore.Status == RunStatuses.Success, Log());
        Assert.True(File.Exists(Path.Combine(folder, "site.tar")));
        Assert.Equal(withDatabase, File.Exists(Path.Combine(folder, "db", "mariadb", "shop.sql")));
    }

    [Fact]
    public void File_and_database_streams_share_the_receivers_byte_limit()
    {
        var tar = Folders();
        var grant = Combined(tar.Length + Enumerable.Range(0, 5).Sum(i => Sql(i).Length) - 1);
        SetReplies(grant, tar);
        Assert.Equal(RunStatuses.Error, Run(grant).Status);
        Assert.Contains(Messages.SnapshotLimit, Log(), StringComparison.Ordinal);
        Assert.Empty(Sets());
    }

    private SnapshotGrant SqliteGrant(long limit = 1_000_000, int seconds = 30) =>
        SnapshotGrant.Approve(_task, _seed, "/srv", "site", Policy, limit, TimeSpan.FromSeconds(seconds),
            scope: new SnapshotScope(["/srv/site"], ["/srv/site/cache"], DbEngines.Sqlite, 0,
                ["/srv/site/Проект A/private.db", "/srv/site/Проект B/private.db"]),
            databaseIds: [new string('a', 64), new string('b', 64)]);

    private byte[] SqliteFile(int value)
    {
        string path = _temp.Combine(Guid.NewGuid().ToString("N"));
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE items(id INTEGER PRIMARY KEY); INSERT INTO items VALUES ($value)";
            command.Parameters.AddWithValue("$value", value);
            command.ExecuteNonQuery();
        }
        return File.ReadAllBytes(path);
    }

    private static byte[] SqliteFrame(SnapshotGrant grant, int index, byte[] bytes) =>
        FrameBody(SnapshotWire.SqliteMagic, SnapshotWire.SqlitePin(grant.Pin, grant.DatabaseIds[index]), bytes);

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void SQLite_and_files_share_one_command_and_a_successful_restore(string format)
    {
        _task.Archive.Format = format;
        var grant = SqliteGrant();
        var a = SqliteFrame(grant, 0, SqliteFile(17));
        var b = SqliteFrame(grant, 1, SqliteFile(18));
        byte[] tar = Frame(_id, sqlite: true);
        _peer.Bytes = [.. a, .. b, .. tar];
        var first = Run(grant);
        Assert.True(first.Status == RunStatuses.Success, Log());
        Assert.Equal(3, first.FilesProcessed);
        Assert.Equal(["#1", "#2"], first.Databases.Select(db => db.Name));
        Assert.DoesNotContain("private.db", Log(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private.sqlite", Log(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SnapshotWire.Command, Assert.Single(_peer.Commands));
        var set = Assert.Single(Sets());
        var remote = set.Header.Remote!;
        Assert.Equal("2.3", remote.HelperVersion);
        Assert.NotNull(remote.DatabaseWindow);
        Assert.Equal(remote.DatabaseWindow, remote.SnapshotWindow);
        Assert.Equal(grant.Scope!.Databases, set.Header.Databases.Select(d => d.Name));
        Assert.Equal(2, remote.SnapshotDatabaseCount);
        string folder = _temp.Combine("from-snapshot");
        var restore = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Sets = [set], Set = set, TargetFolder = folder, Access = new ArchiveAccess(_platform.Archives, null),
        }, TestContext.Current.CancellationToken);
        Assert.True(restore.Status == RunStatuses.Success, Log());
        string readme = File.ReadAllText(Path.Combine(folder, "README.txt"));
        Assert.Contains(Messages.SnapshotReadmeSqlite, readme, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.SnapshotReadmeSql, readme, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(folder, "*.tar"));
        for (int i = 0; i < 2; i++)
        {
            var database = set.Header.Databases[i];
            Assert.Contains(database.Name!, readme, StringComparison.Ordinal);
            Assert.EndsWith(".sqlite", database.File, StringComparison.Ordinal);
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(folder, database.File!), Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            };
            using var db = new SqliteConnection(connection.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT id FROM items";
            Assert.Equal(17L + i, command.ExecuteScalar());
        }

        // All of these failures, including a failed cleanup after all payloads,
        // must leave the original date as the sole published set.
        byte[] invalid = SqliteFile(19);
        invalid[18] = 2;
        byte[] badDigest = (byte[])b.Clone();
        badDigest[^1] ^= 1;
        byte[][] malformed =
        [
            [.. b, .. a, .. tar], [.. a, .. a, .. tar], [.. a, .. badDigest, .. tar],
            [.. a, .. SqliteFrame(grant, 1, invalid), .. tar], [.. a, .. b, .. b, .. tar],
            [.. a, .. b], [.. a, .. b, .. tar, 1], [.. a, .. b, .. Frame(_id)], tar,
        ];
        foreach (byte[] reply in malformed)
        {
            _peer.Bytes = reply;
            Assert.Equal(RunStatuses.Error, Run(grant).Status);
            Assert.Equal(set.Header.SetName, Assert.Single(Sets()).Header.SetName);
        }
        _peer.Bytes = [.. a, .. b, .. tar];
        _peer.Exit = new SshExit(71, "server details");
        Assert.Equal(Messages.SnapshotCleanup, Run(grant).ErrorMessage);
        Assert.DoesNotContain("server details", Log(), StringComparison.Ordinal);
        Assert.Equal(set.Header.SetName, Assert.Single(Sets()).Header.SetName);
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void SQLite_failure_before_the_tar_reports_local_diagnostics_and_never_opens_a_second_snapshot(string format)
    {
        _task.Archive.Format = format;
        var grant = SqliteGrant();
        foreach (var (code, message) in new (int, string)[]
        {
            (68, Messages.SnapshotNoSpace), (79, Messages.SnapshotSqliteFailed),
            (81, Messages.SnapshotSqliteNoSpace), (82, Messages.SnapshotSqliteUnavailable),
        })
        {
            _peer.Exit = new SshExit(code, "unknown text");
            _peer.Commands.Clear();
            var result = Run(grant);
            Assert.Equal(RunStatuses.Error, result.Status);
            Assert.Equal(message, result.ErrorMessage);
            Assert.Equal(code == 68, result.VssFailed);
            Assert.Equal(SnapshotWire.Command, Assert.Single(_peer.Commands));
            Assert.DoesNotContain("unknown text", Log(), StringComparison.Ordinal);
            Assert.Empty(Sets());
        }
        _peer.Exit = new SshExit(0, "");
        byte[] file = SqliteFile(42);
        _peer.Bytes = [.. SqliteFrame(grant, 0, file), .. SqliteFrame(grant, 1, file), .. Frame(_id, sqlite: true)];
        Assert.Equal(Messages.SnapshotLimit, Run(SqliteGrant(file.Length * 2 - 1)).ErrorMessage);
        Assert.Equal(Messages.SnapshotLimit, Run(SqliteGrant(file.Length * 2 + 1)).ErrorMessage);
        _peer.OnStart = token => token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        Assert.Equal(Messages.SnapshotDeadline, Run(SqliteGrant(seconds: 1)).ErrorMessage);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _peer.OnStart = _ => cancel.Cancel();
        Assert.Equal(RunStatuses.Aborted, Run(grant, cancel.Token).Status);
        Assert.Empty(Sets());
    }

    [Fact]
    public void SQLite_only_changes_bind_reviews_and_detect_replays_even_without_regular_tar_files()
    {
        var grant = SqliteGrant();
        byte[] tar = Frame(_id, empty: true, sqlite: true);
        byte[] first = SqliteFrame(grant, 0, SqliteFile(17));
        byte[] second = SqliteFrame(grant, 1, SqliteFile(18));
        byte[] newer = SqliteFrame(grant, 1, SqliteFile(19));
        _peer.Bytes = [.. first, .. second, .. tar];
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        _peer.Bytes = [.. first, .. newer, .. tar];
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        Assert.True(Run(grant).Status == RunStatuses.Success, Log());
        _peer.Bytes = [.. first, .. second, .. tar];
        var result = Run(grant);
        Assert.Equal(Messages.SnapshotReviewRequired, result.ErrorMessage);
        var review = Assert.IsType<SnapshotReview>(result.SnapshotReview);
        Assert.True(review.Rollback);
        Assert.Equal("SQLite #2", Assert.Single(review.Differences).PathKey);
        Assert.Equal(3, Sets().Count);
    }

    private static byte[] Frame(string id, bool empty = false, bool sqlite = false)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "site/"));
            if (sqlite)
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "site/Проект A/"));
                writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "site/Проект B/"));
            }
            if (!empty)
            {
                using var data = new MemoryStream("marker"u8.ToArray());
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "site/record") { DataStream = data });
            }
        }
        return FrameTar(id, tar.ToArray());
    }

    internal static byte[] FrameTar(string id, byte[] bytes) =>
        FrameBody(SnapshotWire.Magic, SnapshotWire.BoundHash(id, Policy), bytes);

    private static byte[] FrameBody(ReadOnlySpan<byte> magic, byte[] pin, byte[] bytes)
    {
        using var wire = new MemoryStream();
        wire.Write(magic);
        wire.Write(pin);
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        wire.Write(length[..4]);
        wire.Write(bytes);
        wire.Write(new byte[4]);
        BinaryPrimitives.WriteInt64BigEndian(length, bytes.Length);
        wire.Write(length);
        wire.Write(SHA256.HashData(bytes));
        return wire.ToArray();
    }

    internal sealed class Peer : ISshConnector, ISshSession
    {
        public byte[] Bytes { get; set; } = [];
        public string HostKeySha256 { get; set; } = HostKey;
        public SshExit Exit { get; set; } = new(0, "");
        public List<string> Commands { get; } = [];
        public Action<CancellationToken>? OnStart { get; set; }
        public int Connections { get; private set; }

        public ISshSession Connect(SshTarget target, CancellationToken cancellationToken)
        {
            Connections++;
            return this;
        }

        public ISshCommand Start(string command, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            OnStart?.Invoke(cancellationToken);
            return new Transfer(Bytes, Exit);
        }

        public void Dispose() { }
    }

    private sealed class Transfer(byte[] bytes, SshExit exit) : ISshCommand
    {
        public Stream Output { get; } = new MemoryStream(bytes, writable: false);
        public long Buffered => 0;
        public SshExit WaitForExit() => exit;
        public void Dispose() => Output.Dispose();
    }
}
