extern alias SshHelper;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Policy = SshHelper::Custos.Helper.SourcePolicy;

namespace Custos.Linux.Tests;

/// <summary>Opt-in only on a disposable runner. No SSH account, service or persistent installation.</summary>
[Collection(HelperLabGroup.Name)]
public sealed class HelperProcessTests
{
    [Fact]
    public async Task Published_helper_releases_the_volume_on_success_disconnect_and_stall()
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
            using var archive = HelperSnapshotTests.Receive(await TransferAsync("read"), policy.RelativeRoot, SHA256.HashData(json));
            Assert.Equal("before", HelperSnapshotTests.Contents(archive)["site/record"]);

            // More data than a pipe can buffer. Both a disconnected peer and a peer that stops reading
            // while keeping the channel open must leave only the original volume.
            using (var large = File.Create(Path.Combine(policy.Root, "large")))
            {
                large.SetLength(8 * 1024 * 1024);
            }
            await TransferAsync("disconnect");
            await TransferAsync("stall");
        }
        finally
        {
            File.Delete(path);
        }

        async Task<byte[]> TransferAsync(string mode)
        {
            var start = new ProcessStartInfo("/usr/bin/unshare")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                ArgumentList = { "--mount", "--propagation", "private", executable, id },
            };
            start.Environment.Clear();
            start.Environment["LC_ALL"] = "C";
            start.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
            start.Environment["SSH_ORIGINAL_COMMAND"] = SnapshotWire.Command;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            stop.CancelAfter(TimeSpan.FromSeconds(90));
            using var process = Process.Start(start) ?? throw new IOException("Cannot start the helper.");
            using var wire = new MemoryStream();
            try
            {
                var pipe = process.StandardOutput.BaseStream;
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
                }
                await process.WaitForExitAsync(stop.Token);
                Assert.Equal(mode switch { "read" => 0, "stall" => 75, _ => 74 }, process.ExitCode);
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
}
