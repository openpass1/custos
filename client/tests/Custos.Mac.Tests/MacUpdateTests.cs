using System.Diagnostics;
using System.Text.Json;
using Custos.Core;
using Custos.Core.Monitor;
using Custos.Service;
using Custos.Service.Agent;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Mac.Tests;

public sealed class MacUpdateTests
{
    [Fact]
    public async Task An_unavailable_identity_refuses_the_local_update_before_contacting_GitHub()
    {
        using var agent = new AgentService(new ServiceInfo(RunMode.Service), new AgentEvents(), NullLogger<AgentService>.Instance);
        var result = await agent.UpdateProgramAsync("test", TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal(Messages.MacUpdateKeyUnavailable, result.Message);
        Assert.False(agent.GetSnapshot().ProgramUpdate.Installing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Installer_refusal_finishes_promptly_and_only_bootstraps_a_missing_job(bool running)
    {
        var folder = TestPlace.NewFolder("installer");
        var process = StartUpdate(folder, "1", running);
        var token = TestContext.Current.CancellationToken;
        var reason = await AgentService.MacInstallerFailureAsync(process, TimeSpan.FromMinutes(10), token)
            .WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.Equal(Messages.MacInstallerRejected, reason);
        using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "result.json")));
        Assert.False(result.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(result.RootElement.GetProperty("rolled_back").GetBoolean());
        Assert.Equal("installer exit 1", result.RootElement.GetProperty("message").GetString());
        var calls = File.ReadAllLines(Path.Combine(folder, "launch.log"));
        string[] expected = running ? ["print", "kickstart"] : ["print", "bootstrap", "kickstart"];
        Assert.Equal(expected, calls);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("143")]
    public async Task Success_or_an_interrupted_installer_requires_restart_or_timeout(string code)
    {
        var folder = TestPlace.NewFolder("restart");
        var process = StartUpdate(folder, code, running: true);
        var token = TestContext.Current.CancellationToken;
        await process.WaitForExitAsync(token);
        Assert.Equal(0, process.ExitCode);
        var failure = AgentService.MacInstallerFailureAsync(process, TimeSpan.FromMilliseconds(250), token);
        Assert.False(failure.IsCompleted);
        Assert.Equal(Messages.MacInstallerNoStop, await failure);
    }

    [Fact]
    public async Task Stopping_the_service_leaves_the_result_to_the_new_agent()
    {
        var folder = TestPlace.NewFolder("handoff");
        var process = StartUpdate(folder, "0", running: true);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(stop.Token);
        var failure = AgentService.MacInstallerFailureAsync(process, TimeSpan.FromMinutes(10), stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => failure);
        Assert.True(File.Exists(Path.Combine(folder, "result.json")));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_new_process_requires_the_matching_final_installer_result(bool ok, bool rolledBack)
    {
        var pending = new PendingUpdate { FromVersion = "1.7.4", ToVersion = "1.99.1" };
        string path = Path.Combine(TestPlace.NewFolder("reply"), "result.json");
        var result = new UpdaterResult { Ok = true, FromVersion = "1.7.3", ToVersion = pending.ToVersion };
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(result, MonitorJsonContext.Default.UpdaterResult));
        var outcome = AgentService.ConfirmMacReceiptAsync(pending, path, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(outcome.IsCompleted);
        result.FromVersion = pending.FromVersion;
        result.Ok = ok;
        result.RolledBack = rolledBack;
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(result, MonitorJsonContext.Default.UpdaterResult));
        Assert.Equal(ok && !rolledBack, await outcome is not null);
    }

    [Fact]
    public void Two_attempts_at_the_same_release_have_distinct_receipts_across_restarts()
    {
        var pending = new PendingUpdate { FromVersion = "1.7.4", ToVersion = "1.99.1" };
        string legacy = AgentService.MacReceiptPath(pending);
        Assert.Equal("update-result.json", Path.GetFileName(legacy));
        var first = new ProcessStartInfo();
        AgentService.PrepareMacReceipt(pending, first);
        var persisted = JsonSerializer.SerializeToUtf8Bytes(pending, MonitorJsonContext.Default.PendingUpdate);
        var retry = new ProcessStartInfo();
        AgentService.PrepareMacReceipt(pending, retry);
        var restored = JsonSerializer.Deserialize(persisted, MonitorJsonContext.Default.PendingUpdate)!;
        Assert.Equal(AgentService.MacReceiptPath(restored), Assert.Single(first.ArgumentList));
        Assert.Equal(AgentService.MacReceiptPath(pending), Assert.Single(retry.ArgumentList));
        Assert.NotEqual(first.ArgumentList[0], retry.ArgumentList[0]);
        Assert.NotEqual(legacy, first.ArgumentList[0]);
    }

    [Fact]
    public async Task A_missing_installer_result_cannot_confirm_success_or_block_work_indefinitely()
    {
        var pending = new PendingUpdate { FromVersion = "1.7.4", ToVersion = "1.99.1" };
        string path = Path.Combine(TestPlace.NewFolder("missing"), "result.json");
        var token = TestContext.Current.CancellationToken;
        var outcome = AgentService.ConfirmMacReceiptAsync(pending, path, TimeSpan.FromMilliseconds(50), token);
        Assert.Null(await outcome.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.False(File.Exists(path));
    }

    private static Process StartUpdate(string folder, string code, bool running)
    {
        // Exercise the real shell wrapper, never Installer or launchd (the Mac CI runs as root).
        string script = AgentService.UpdateScript.ReplaceLineEndings("\n")
            .Replace("sleep 2", ":", StringComparison.Ordinal)
            .Replace("/usr/sbin/installer", "/bin/sh fake-installer", StringComparison.Ordinal)
            .Replace("/bin/launchctl", "/bin/sh fake-launchctl", StringComparison.Ordinal);
        Assert.DoesNotContain("/usr/sbin/installer", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/bin/launchctl", script, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(folder, "fake-installer"), "echo 'installer: private detail'\nexit " + code);
        File.WriteAllText(Path.Combine(folder, "fake-launchctl"), "echo \"$1\" >>launch.log\nexit " + (running ? "0" : "1"));
        return Process.Start(new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            WorkingDirectory = folder,
            ArgumentList = { "-c", script, "update.sh", "dummy.pkg", "1.7.4", "1.99.1", "test", "test.plist", "update.log", "result.json" },
        })!;
    }
}
