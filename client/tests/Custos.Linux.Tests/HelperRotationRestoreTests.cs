using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service;
using Custos.Service.Agent;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

[Collection(ApplicationRestartGroup.Name)]
public sealed class HelperRotationRestoreTests
{
    [Fact]
    public async Task Removal_excludes_restore_and_receipt_preview_and_releases_the_reader_on_refusal()
    {
        Assert.SkipWhen(TestPlace.Installed, "Requires the test agent's private database.");
        var token = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(30);
        using var agent = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance);
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(timeout, token);
            string folder = TestPlace.NewFolder("helper-restore");
            var request = new RestoreStartRequest { Folder = folder, Location = "missing.zip", SetRunId = TaskDefinition.NewId() };
            var preview = PipeMessage.Request(1, PipeProtocol.Methods.RecoveryPreview,
                new RecoveryRequest(request, null), IpcJsonContext.Default.RecoveryRequest);
            var removal = new HelperRequest { Action = "rotation-remove", TaskId = TaskDefinition.NewId(), Confirmed = true };
            // Pause the service inside the removal request, before the missing ticket
            // is rejected. No NTFS archive or actual removal is needed for this race.
            using var resume = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempt = Task.Run(() => agent.HandleLocalHelper(removal, "admin", null, "lab", () =>
            {
                entered.TrySetResult();
                return resume.Wait(timeout, token);
            }, token), token);
            try
            {
                await entered.Task.WaitAsync(timeout, token);
                var busy = Assert.Throws<AgentRequestException>(() => agent.StartRestore(request, "admin"));
                Assert.Equal(Messages.RestoreAlreadyRunning, busy.Message);
                var conflict = Assert.Throws<AgentRequestException>(() =>
                    agent.HandleRecovery("admin", 1, preview, static () => true, token));
                Assert.Equal(PipeProtocol.Errors.Conflict, conflict.Code);
            }
            finally
            {
                resume.Set();
                await attempt.WaitAsync(timeout, token);
            }
            Assert.False((await attempt).Ok);
            // Both the removal refusal and a failed selection must release the reader.
            for (int i = 0; i < 2; i++)
            {
                var error = Assert.Throws<AgentRequestException>(() => agent.StartRestore(request, "admin"));
                Assert.Equal(PipeProtocol.Errors.NotFound, error.Code);
            }
        }
        finally
        {
            await agent.StopAsync(token);
        }
    }
}
