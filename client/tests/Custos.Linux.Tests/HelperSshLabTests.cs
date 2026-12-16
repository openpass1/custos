extern alias SshHelper;

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Policy = SshHelper::Custos.Helper.SourcePolicy;

namespace Custos.Linux.Tests;

/// <summary>Disposable CI machine only. The daemon has its own mount namespace, account table,
/// host key, allow-list and loopback port. No system account, daemon or SSH configuration is edited.</summary>
[Collection(HelperLabGroup.Name)]
public sealed class HelperSshLabTests
{
    [Fact]
    public async Task Forced_keys_isolate_their_roots_and_a_failed_snapshot_never_publishes_a_backup()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_HELPER_SSH_LAB") == "1", "Needs the disposable SSH lab.");
        string? executable = Environment.GetEnvironmentVariable("CUSTOS_HELPER_LAB");
        Assert.NotNull(executable);
        Assert.True(Path.IsPathFullyQualified(executable) && File.Exists(executable));
        Assert.True(Disks.CanLvm && Disks.Have("unshare", "sshd", "ssh-keygen", "mount", "tar"));
        Assert.True(Directory.Exists("/etc/custos/helper.d") && Directory.Exists("/run/sshd"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var token = timeout.Token;

        using var disk = new Disks.LvmVolume(320, 128);
        var origin = Assert.IsType<LogicalVolume>(Lvm.Get(disk.Group, "data"));
        var policy = new Policy(disk.MountPoint, Path.Combine(disk.MountPoint, "site"), "ext4",
            StrictLvmSnapshot.OriginUuid(origin), 16, 30);
        using var site = new Source(policy, "first");
        using var docs = new Source(policy with { Root = Path.Combine(disk.MountPoint, "docs") }, "second");
        using var daemon = new LabDaemon();
        await daemon.StartAsync(executable, site, docs, token);
        var first = daemon.Target(site);
        var second = daemon.Target(docs);

        // The server actually presents its ephemeral host key. A stale pin fails before authentication.
        var stale = first with { HostKeySha256 = SshKeys.Fingerprint(new byte[32]) };
        var changed = Assert.Throws<SshHostKeyException>(() => SshNetConnector.Instance.Connect(stale, token));
        Assert.Equal(first.HostKeySha256, changed.Actual);
        Assert.Equal(stale.HostKeySha256, changed.Expected);

        using (var session = SshNetConnector.Instance.Connect(first, token))
        {
            foreach (string command in new[] { "info", "--recover", "--prepare-policy", "tar-since 0 gzip",
                SnapshotWire.Command + " docs", SnapshotWire.Command + "\n", SnapshotSetup.InfoCommand + " docs" })
            {
                Refused(session, command, 64, token);
            }
            using var query = session.Start(SnapshotSetup.InfoCommand, token);
            byte[] metadata = new byte[SnapshotSetup.InfoLimit + 1];
            int size = await query.Output.ReadAtLeastAsync(metadata, metadata.Length, false, token);
            Assert.Equal(0, query.WaitForExit().Code);
            SnapshotSourceInfo info = SnapshotSetup.ParseInfo(metadata.AsSpan(0, size), site.Id, site.Policy.Root);
            Assert.Equal(Convert.ToHexString(site.Hash), info.PolicySha256);
            Assert.Equal(site.Policy.Mount, info.Mount);
            Assert.Equal(site.Policy.TimeoutSeconds, info.TimeoutSeconds);
            Assert.Equal(site.Policy.Extents, info.Extents);
            Assert.Equal(["data"], disk.Volumes());
        }

        BackupAndRestore(site, first, token);
        BackupAndRestore(docs, second, token);
        AssertReleased(disk);

        // Both failures must clean up by themselves, before another request can run orphan recovery.
        foreach (bool cancel in new[] { false, true })
        {
            await InterruptPausedReaderAsync(first, Path.Combine(site.Policy.Root, "large"), cancel, token);
            using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(token);
            cleanup.CancelAfter(TimeSpan.FromSeconds(60));
            while (disk.Volumes().Count != 1 || SnapshotFolders().Any())
            {
                await Task.Delay(200, cleanup.Token);
            }
            AssertReleased(disk);
        }

        // Revoke only the first public key. Neither a cached session nor a daemon restart is involved.
        daemon.Authorize(docs);
        var revoked = Assert.Throws<SshFailedException>(() => SshNetConnector.Instance.Connect(first, token));
        Assert.Equal(Messages.Format(Messages.RemoteKeyRefused, $"{first.Host}:{first.Port}", first.User), revoked.Message);
        BackupAndRestore(docs, second, token);
        AssertReleased(disk);

        // Consume only extents from this test's loop device. Free space inside ext4 cannot help.
        Disks.Run("lvcreate", "-q", "-y", "-Wy", "-n", "reserve", "-l", "100%FREE", disk.Group);
        try
        {
            using (var session = SshNetConnector.Instance.Connect(second, token))
            {
                Refused(session, SnapshotSetup.InfoCommand, 68, token);
                Refused(session, SnapshotWire.Command, 68, token);
            }
            BackupAndRestore(docs, second, token, noSpace: true);
        }
        finally
        {
            Disks.Run("lvremove", "-q", "-y", "-f", disk.Group + "/reserve");
        }
        AssertReleased(disk);
    }

    private static void Refused(ISshSession session, string operation, int code, CancellationToken token)
    {
        using var command = session.Start(operation, token);
        Assert.Equal(-1, command.Output.ReadByte());
        var status = command.WaitForExit();
        Assert.Equal(code, status.Code);
        Assert.True(string.IsNullOrEmpty(status.Errors));
    }

    private static async Task InterruptPausedReaderAsync(SshTarget target, string path, bool cancel, CancellationToken token)
    {
        using (var file = File.Create(path))
        {
            file.SetLength(64L * 1024 * 1024);
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var session = SshNetConnector.Instance.Connect(target, token);
        ISshCommand? command = null;
        try
        {
            command = session.Start(SnapshotWire.Command, stop.Token);
            var magic = new byte[SnapshotWire.Magic.Length];
            await command.Output.ReadExactlyAsync(magic, token);
            Assert.Equal(SnapshotWire.Magic.ToArray(), magic);

            // Leave SSH.NET receiving while the destination is paused. The window must fill
            // and stay bounded with the snapshot still live, well before the Helper timeout.
            const long window = 4L * 1024 * 1024;
            using var fill = CancellationTokenSource.CreateLinkedTokenSource(token);
            fill.CancelAfter(TimeSpan.FromSeconds(10));
            while (command.Buffered < window)
            {
                await Task.Delay(20, fill.Token);
            }
            await Task.Delay(100, fill.Token);
            Assert.Equal(window, command.Buffered);
            Assert.NotEmpty(SnapshotFolders());
            if (cancel)
            {
                await stop.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.Throws<IOException>(() => command.Output.ReadByte());
            }
        }
        finally
        {
            // In the disconnect case the session must release the blocked receive callback
            // on its own. Disposing the command first would hide a deadlock here.
            try
            {
                await Task.Run(session.Dispose, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), token);
            }
            finally
            {
                command?.Dispose();
            }
        }
    }

    private const string SnapshotFolder = "/run/custos-helper-lvm";

    private static IEnumerable<string> SnapshotFolders() =>
        Directory.EnumerateDirectories(SnapshotFolder, "custos-helper-snap-*");

    private static void AssertReleased(Disks.LvmVolume disk)
    {
        Assert.Equal(["data"], disk.Volumes());
        Assert.Empty(SnapshotFolders());
        Assert.Empty(MountTable.Read().Below(SnapshotFolder));
        Assert.NotNull(MountTable.Read().At(disk.MountPoint));
    }

    private static void BackupAndRestore(Source source, SshTarget target, CancellationToken token, bool noSpace = false)
    {
        var platform = new LocalBackupPlatform();
        platform.SshKeySeeds["key"] = source.Seed;
        string destination = TestPlace.NewFolder("ssh-copy");
        var task = new TaskDefinition
        {
            Name = "SSH lab",
            BackupType = BackupTypes.Full,
            Sources =
            [
                new TaskSource
                {
                    Kind = SourceKinds.Ssh, Host = target.Host, Port = target.Port, User = target.User,
                    CredentialId = "key", HostKeySha256 = target.HostKeySha256, SnapshotGrantId = source.Id,
                },
            ],
            Archive = new ArchiveOptions { Format = ArchiveFormats.Zip, Level = 1 },
            Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = destination }],
            Verify = new VerifyOptions { EveryRuns = 1 },
        };
        var log = new LabLog();
        using var gate = new PauseGate();
        var request = new BackupRequest
        {
            Task = task, RunId = Guid.NewGuid().ToString(), Trigger = RunTriggers.Manual, StartedAt = DateTimeOffset.UtcNow,
            Snapshot = SnapshotGrant.Approve(task, source.Seed, source.Policy.Mount, source.Policy.RelativeRoot,
                source.Hash, 16 * 1024 * 1024, TimeSpan.FromSeconds(60)),
        };
        var result = new BackupEngine(platform, new MemoryFileStateStore(), log).Run(request, gate, token);
        // Folder-only scanning would miss both a valid ZIP and an archive published by mistake.
        var access = new ArchiveAccess(platform.Archives, null);
        var sets = SetCatalog.Scan(destination, task.Id, access);
        if (noSpace)
        {
            Assert.Equal(RunStatuses.Error, result.Status);
            Assert.True(result.VssFailed);
            Assert.Equal(Messages.SnapshotNoSpace, result.ErrorMessage);
            Assert.Contains(Messages.SnapshotNoSpace, log.Errors);
            Assert.Empty(sets);
            Assert.Empty(Directory.EnumerateFiles(destination, "*.zip", SearchOption.AllDirectories));
            var report = RunReports.Finish(new RunRecord
            {
                RunId = request.RunId, TaskId = task.Id, TaskName = task.Name, Trigger = request.Trigger,
                BackupType = result.BackupType, StartedAt = request.StartedAt, Status = result.Status,
                ErrorMessage = result.ErrorMessage, Errors = result.Errors, Remote = result.Remote,
            }, result, null);
            Assert.Equal(RunStatuses.Error, report.Status);
            Assert.Equal(Messages.SnapshotNoSpace, report.ErrorMessage);
            return;
        }

        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.True(Assert.Single(result.Verify.Checks).Ok);
        var set = Assert.Single(sets);
        string restored = TestPlace.NewFolder("ssh-restore");
        var restore = new RestoreEngine(log).Run(new RestoreRequest
        {
            Sets = sets, Set = set, TargetFolder = restored, Access = access,
        }, token);
        Assert.Equal(RunStatuses.Success, restore.Status);
        string root = source.Policy.RelativeRoot;
        string archive = Assert.Single(Directory.EnumerateFiles(restored, "*.tar", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(restored, root + ".tar"), archive);
        using var stream = File.OpenRead(archive);
        var record = Assert.Single(HelperSnapshotTests.Contents(stream));
        Assert.Equal(root + "/record", record.Key);
        Assert.Equal(source.Marker, record.Value);
    }

    private sealed class LabLog : IRunLog
    {
        public List<string> Errors { get; } = [];

        public void Write(RunLogLevel level, string message)
        {
            if (level == RunLogLevel.Error)
            {
                Errors.Add(message);
            }
        }
    }

    private sealed class Source : IDisposable
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public byte[] Seed { get; } = SshKeys.NewSeed();
        public Policy Policy { get; }
        public string Marker { get; }
        public byte[] Hash { get; }
        private string Config => "/etc/custos/helper.d/" + Id + ".json";

        public Source(Policy policy, string marker)
        {
            Policy = policy;
            Marker = marker;
            Directory.CreateDirectory(policy.Root);
            File.WriteAllText(Path.Combine(policy.Root, "record"), marker);
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(policy);
            Hash = SHA256.HashData(json);
            using var file = new FileStream(Config, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            file.Write(json);
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(Seed);
            File.Delete(Config);
        }
    }

    private sealed class LabDaemon : IDisposable
    {
        private const string Address = "127.0.0.1";
        private readonly string _home = "/run/custos-ssh-lab-" + Guid.NewGuid().ToString("N");
        private readonly string _login = "custoslab" + Guid.NewGuid().ToString("N")[..12];
        private int _port;
        private string? _fingerprint;
        private Process? _process;

        public SshTarget Target(Source source) => new(Address, _port, _login, source.Seed, _fingerprint);

        public void Authorize(params Source[] sources)
        {
            string path = Path.Combine(_home, "authorized_keys");
            File.WriteAllLines(path, sources.Select(s =>
                $"restrict,from=\"{Address}\",command=\"/bin/sh {_home}/launch {s.Id}\" {SshKeys.PublicKeyLine(s.Seed, "lab")}"));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        public async Task StartAsync(string executable, Source first, Source second, CancellationToken token)
        {
            Directory.CreateDirectory(_home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using (var listener = new TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                _port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            string key = Path.Combine(_home, "host");
            Disks.Run("ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", key, "-C", "lab");
            _fingerprint = SshKeys.Fingerprint(Convert.FromBase64String(File.ReadAllText(key + ".pub").Split(' ')[1]));

            // The namespace needs OpenSSH's unprivileged user and one synthetic UID 0 login for LVM.
            // It has no valid password hash. No real login can match AllowUsers or the ephemeral keys.
            string sshd = File.ReadLines("/etc/passwd").Single(line => line.StartsWith("sshd:", StringComparison.Ordinal));
            File.WriteAllLines(Path.Combine(_home, "passwd"), [sshd, $"{_login}:x:0:0:lab:{_home}:/bin/sh"]);
            File.CreateSymbolicLink(Path.Combine(_home, "helper"), executable);
            File.WriteAllText(Path.Combine(_home, "launch"), """
                set -eu
                exec /usr/bin/env -i LC_ALL=C PATH=/usr/sbin:/usr/bin:/sbin:/bin "SSH_ORIGINAL_COMMAND=${SSH_ORIGINAL_COMMAND-}" \
                    /usr/bin/unshare --mount --propagation private "$HOME/helper" "$1"
                """);
            Authorize(first, second);
            File.WriteAllText(Path.Combine(_home, "config"), $"""
                AddressFamily inet
                ListenAddress {Address}
                Port {_port.ToString(CultureInfo.InvariantCulture)}
                HostKey {key}
                PidFile {_home}/pid
                AuthorizedKeysFile {_home}/authorized_keys
                AllowUsers {_login}@{Address}
                PermitRootLogin forced-commands-only
                AuthenticationMethods publickey
                PubkeyAuthentication yes
                PasswordAuthentication no
                KbdInteractiveAuthentication no
                UsePAM no
                UseDNS no
                DisableForwarding yes
                PermitTunnel no
                PermitTTY no
                PermitUserEnvironment no
                PermitUserRC no
                PrintMotd no
                PrintLastLog no
                StrictModes yes
                LogLevel ERROR
                """);

            // The bind mount is local to this daemon. Only the two controlled filenames below are shell inputs.
            var start = new ProcessStartInfo("/usr/bin/unshare")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                ArgumentList =
                {
                    "--mount", "--propagation", "private", "/bin/sh", "-ec",
                    "/usr/bin/mount --bind \"$1\" /etc/passwd && exec /usr/sbin/sshd -D -e -f \"$2\"",
                    "lab", Path.Combine(_home, "passwd"), Path.Combine(_home, "config"),
                },
            };
            start.Environment.Clear();
            start.Environment["LC_ALL"] = "C";
            start.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
            _process = Process.Start(start) ?? throw new IOException("Cannot start the private SSH daemon.");
            _process.BeginErrorReadLine();
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(token);
            ready.CancelAfter(TimeSpan.FromSeconds(15));
            while (!_process.HasExited)
            {
                using var probe = new TcpClient(AddressFamily.InterNetwork);
                try
                {
                    await probe.ConnectAsync(IPAddress.Loopback, _port, ready.Token);
                    return;
                }
                catch (SocketException)
                {
                    await Task.Delay(100, ready.Token);
                }
            }
            Assert.Fail("The private loopback daemon exited before accepting a connection.");
        }

        public void Dispose()
        {
            try
            {
                if (_process is { HasExited: false })
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit();
                }
            }
            finally
            {
                _process?.Dispose();
                if (Directory.Exists(_home))
                {
                    Directory.Delete(_home, recursive: true);
                }
            }
        }
    }
}
