using System.Buffers.Binary;
using System.Formats.Tar;
using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Tests;

public sealed class SnapshotSessionTests : IDisposable
{
    private static readonly byte[] Policy = SHA256.HashData("local policy"u8);
    internal static ReadOnlySpan<byte> TestPolicy => Policy;
    private static readonly string HostKey = SshKeys.Fingerprint(new byte[32]);
    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private readonly MemoryFileStateStore _store = new();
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

    private BackupResult Run(SnapshotGrant? grant, CancellationToken? token = null)
    {
        using var gate = new PauseGate();
        return new BackupEngine(_platform, _store, _log).Run(new BackupRequest
        {
            Task = _task, RunId = Guid.NewGuid().ToString(), Trigger = RunTriggers.Manual,
            StartedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddDays(_day++),
            Snapshot = grant, LogEveryFile = true, DebugLogging = true, RemoteRetryDelay = TimeSpan.Zero,
        }, gate, token ?? TestContext.Current.CancellationToken);
    }

    private List<StoredSet> Sets() =>
        Directory.Exists(_temp.Combine("backup"))
            ? [.. SetCatalog.Scan(_temp.Combine("backup"), _task.Id, new ArchiveAccess(_platform.Archives, null))] : [];

    private string Log() => string.Join(Environment.NewLine, _log.Lines.Select(l => l.Message));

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

    private static byte[] Frame(string id, bool empty = false)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "site/"));
            if (!empty)
            {
                using var data = new MemoryStream("marker"u8.ToArray());
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "site/record") { DataStream = data });
            }
        }
        return FrameTar(id, tar.ToArray());
    }

    internal static byte[] FrameTar(string id, byte[] bytes)
    {
        using var wire = new MemoryStream();
        wire.Write(SnapshotWire.Magic);
        wire.Write(SnapshotWire.BoundHash(id, Policy));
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
