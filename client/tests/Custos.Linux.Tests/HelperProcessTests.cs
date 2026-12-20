extern alias SshHelper;

using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Entry = SshHelper::Custos.Helper.Program;
using HelperFailure = SshHelper::Custos.Service.Platform.StrictLvmSnapshot.Failure;
using HelperStatus = SshHelper::Custos.Core.Remote.SnapshotStatus;
using Policy = SshHelper::Custos.Helper.SourcePolicy;

namespace Custos.Linux.Tests;

/// <summary>Opt-in only on a disposable runner. No SSH account, service or persistent installation.</summary>
[Collection(HelperLabGroup.Name)]
public sealed class HelperProcessTests
{
    [Fact]
    public void Recovery_cannot_be_requested_through_a_forced_key_or_any_SSH_environment()
    {
        string id = Guid.NewGuid().ToString("N");
        Assert.False(Entry.Allowed([id], "--recover"));
        Assert.False(Entry.Allowed(["--recover"], SnapshotWire.Command));
        Assert.False(Entry.LocalRecovery([id], []));
        Assert.False(Entry.LocalRecovery(["--recover", id], []));
        Assert.False(Entry.LocalRecovery(["--recover"], ["PATH", "SSH_ORIGINAL_COMMAND"]));
        Assert.False(Entry.LocalRecovery(["--recover"], ["SSH_CONNECTION"]));
        Assert.True(Entry.LocalRecovery(["--recover"], ["LC_ALL", "PATH"]));
    }

    [Fact]
    public void Status_uses_verified_failure_markers_and_cleanup_has_priority_over_interruptions()
    {
        var failure = new IOException("No space left on device (arbitrary diagnostic text)");
        HelperStatus Status(HelperStatus stopped = HelperStatus.Success) =>
            Entry.StatusOf(failure, HelperStatus.CreateFailed, stopped);
        Assert.Equal(HelperStatus.CreateFailed, Status());
        failure.Data[typeof(HelperFailure)] = HelperFailure.NoSpace;
        Assert.Equal(HelperStatus.NoSpace, Status());
        failure.Data[typeof(HelperFailure)] = HelperFailure.InvalidSnapshot;
        Assert.Equal(HelperStatus.InvalidSnapshot, Status());
        failure.Data[typeof(HelperStatus)] = HelperStatus.CleanupFailed;
        Assert.Equal(HelperStatus.CleanupFailed, Status(HelperStatus.Interrupted));
        failure.Data.Remove(typeof(HelperStatus));
        failure.Data[typeof(HelperFailure)] = HelperFailure.CleanupFailed;
        Assert.Equal(HelperStatus.CleanupFailed, Status(HelperStatus.TimedOut));
        Assert.Equal(HelperStatus.CleanupFailed, Status(HelperStatus.Interrupted));
    }

    [Fact]
    public async Task Published_helper_releases_the_volume_after_transfer_interruption_or_a_local_recovery()
    {
        string? executable = Environment.GetEnvironmentVariable("CUSTOS_HELPER_LAB");
        Assert.SkipWhen(string.IsNullOrEmpty(executable), "Needs the disposable Helper lab.");
        Assert.True(Disks.CanLvm && File.Exists(executable));
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = Assert.IsType<LogicalVolume>(Lvm.Get(disk.Group, "data"));
        var policy = new Policy(disk.MountPoint, Path.Combine(disk.MountPoint, "site"), "ext4",
            StrictLvmSnapshot.OriginUuid(origin), 16, 15);
        Directory.CreateDirectory(policy.Root);
        File.WriteAllText(Path.Combine(policy.Root, "record"), "before");
        string id = Guid.NewGuid().ToString("N");
        string path = "/etc/custos/helper.d/" + id + ".json";
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(policy);
        using var config = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        try
        {
            config.Write(json);
            config.Flush();
            using var archive = HelperSnapshotTests.Receive(await TransferAsync("read"), policy.RelativeRoot,
                SnapshotWire.BoundHash(id, SHA256.HashData(json)));
            Assert.Equal("before", HelperSnapshotTests.Contents(archive)["site/record"]);

            // More data than a pipe can buffer. Both a disconnected peer and a peer that stops reading
            // while keeping the channel open must leave only the original volume.
            using (var large = File.Create(Path.Combine(policy.Root, "large")))
            {
                large.SetLength(8 * 1024 * 1024);
            }
            await TransferAsync("disconnect");
            await TransferAsync("stall");
            await TransferAsync("interrupt");
            await TransferAsync("kill");
        }
        finally
        {
            File.Delete(path);
        }

        async Task<byte[]> TransferAsync(string mode)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            stop.CancelAfter(TimeSpan.FromSeconds(90));
            using var process = Launch(executable, id, SnapshotWire.Command);
            var diagnostics = process.StandardError.ReadToEndAsync(stop.Token);
            using var wire = new MemoryStream();
            try
            {
                var pipe = process.StandardOutput.BaseStream;
                string? orphan = null;
                if (mode == "read")
                {
                    await pipe.CopyToAsync(wire, stop.Token);
                }
                else
                {
                    byte[] magic = new byte[SnapshotWire.Magic.Length];
                    await pipe.ReadExactlyAsync(magic, stop.Token);
                    Assert.Equal(SnapshotWire.Magic.ToArray(), magic);
                    if (mode == "disconnect")
                    {
                        pipe.Dispose();
                    }
                    else if (mode == "interrupt")
                    {
                        Disks.Run("kill", "-TERM", process.Id.ToString(CultureInfo.InvariantCulture));
                    }
                    else if (mode == "kill")
                    {
                        // This second process cannot see the first one's private mount. Only
                        // the flock prevents it from mistaking the active LV for an orphan.
                        orphan = Assert.Single(disk.Volumes(), name => name != "data");
                        await CheckExitAsync(executable, "--recover", null, SnapshotStatus.Success);
                        Assert.False(process.HasExited);
                        Assert.Contains(orphan, disk.Volumes());
                        process.Kill(entireProcessTree: true);
                    }
                }
                await process.WaitForExitAsync(stop.Token);
                Assert.Empty(await diagnostics);
                if (orphan is not null)
                {
                    Assert.NotEqual(0, process.ExitCode);
                    Assert.Contains(orphan, disk.Volumes());
                    Assert.True(Directory.Exists(Path.Combine("/run/custos-helper-lvm", orphan)));
                    await CheckExitAsync(executable, "--recover", null, SnapshotStatus.Success);
                    Assert.False(Directory.Exists(Path.Combine("/run/custos-helper-lvm", orphan)));
                }
                else
                {
                    var expected = mode switch
                    {
                        "read" => SnapshotStatus.Success,
                        "stall" => SnapshotStatus.TimedOut,
                        "interrupt" => SnapshotStatus.Interrupted,
                        _ => SnapshotStatus.TransferFailed,
                    };
                    Assert.Equal((int)expected, process.ExitCode);
                }
                Assert.Equal(["data"], disk.Volumes());
                return wire.ToArray();
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }
    }

    [Fact]
    public async Task Published_helper_returns_distinct_statuses_without_revealing_diagnostics()
    {
        string? executable = Environment.GetEnvironmentVariable("CUSTOS_HELPER_LAB");
        Assert.SkipWhen(string.IsNullOrEmpty(executable), "Needs the disposable Helper lab.");
        Assert.True(Disks.CanLvm && File.Exists(executable));
        string id = Guid.NewGuid().ToString("N");
        await CheckExitAsync(executable, id, "--recover", SnapshotStatus.Refused);
        await CheckExitAsync(executable, "--recover", SnapshotWire.Command, SnapshotStatus.Refused);
        await CheckExitAsync(executable, id, SnapshotWire.Command, SnapshotStatus.Policy);

        using var disk = new Disks.LvmVolume(320, 128);
        var origin = Assert.IsType<LogicalVolume>(Lvm.Get(disk.Group, "data"));
        string uuid = StrictLvmSnapshot.OriginUuid(origin);
        var policy = new Policy(disk.MountPoint, Path.Combine(disk.MountPoint, "site"), "ext4", uuid, 8, 30);
        Directory.CreateDirectory(policy.Root);
        string path = "/etc/custos/helper.d/" + id + ".json";
        async Task CheckPolicyAsync(Policy candidate, SnapshotStatus expected, string operation = SnapshotWire.Command)
        {
            using var config = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            try
            {
                config.Write(JsonSerializer.SerializeToUtf8Bytes(candidate));
                config.Flush();
                await CheckExitAsync(executable, id, operation, expected);
                Assert.Equal(["data"], disk.Volumes());
            }
            finally
            {
                File.Delete(path);
            }
        }

        await CheckPolicyAsync(policy with { Extents = 0 }, SnapshotStatus.Policy);
        await CheckPolicyAsync(policy with { Extents = origin.GroupFree / origin.ExtentSize + 1 }, SnapshotStatus.NoSpace);
        await CheckPolicyAsync(policy with { OriginUuid = (uuid[0] == 'X' ? "Y" : "X") + uuid[1..] }, SnapshotStatus.SourceChanged);
        // A separate uploads filesystem must stop inspection before even reading the config.
        string uploads = Directory.CreateDirectory(Path.Combine(policy.Root, "wp-content", "uploads")).FullName;
        var extended = policy with
        {
            Scope = new([policy.Root], [policy.Root + "/cache"], "", 0, []), DatabaseIds = [],
        };
        Disks.Run("mount", "-t", "tmpfs", "-o", "size=1m,nosuid,nodev,noexec", "tmpfs", uploads);
        try
        {
            await CheckPolicyAsync(extended, SnapshotStatus.MixedVolumes, SnapshotApplications.Command);
        }
        finally
        {
            Disks.Run("umount", uploads);
        }
        // GNU tar ignores sockets with a warning. A normal tar exit with that warning must
        // still fail, without returning a receipt or the name of the offending socket.
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(policy.Root, "local.sock")));
        await CheckPolicyAsync(policy, SnapshotStatus.ArchiveFailed);
    }

    private static Process Launch(string executable, string argument, string? operation)
    {
        var start = new ProcessStartInfo("/usr/bin/unshare")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "--mount", "--propagation", "private", executable, argument },
        };
        start.Environment.Clear();
        start.Environment["LC_ALL"] = "C";
        start.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        if (operation is not null)
        {
            start.Environment["SSH_ORIGINAL_COMMAND"] = operation;
        }
        return Process.Start(start) ?? throw new IOException("Cannot start the helper.");
    }

    private static async Task CheckExitAsync(string executable, string argument, string? operation, SnapshotStatus expected)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = Launch(executable, argument, operation);
        using var wire = new MemoryStream();
        try
        {
            var output = process.StandardOutput.BaseStream.CopyToAsync(wire, stop.Token);
            var diagnostics = process.StandardError.ReadToEndAsync(stop.Token);
            await process.WaitForExitAsync(stop.Token);
            await output;
            Assert.Empty(await diagnostics);
            Assert.Equal((int)expected, process.ExitCode);
            if (expected == SnapshotStatus.ArchiveFailed)
            {
                Assert.True(wire.ToArray().AsSpan().StartsWith(SnapshotWire.Magic));
            }
            else
            {
                Assert.Equal(0, wire.Length);
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
