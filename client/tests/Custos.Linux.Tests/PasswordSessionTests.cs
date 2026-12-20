using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Tests;
using Custos.Service.Platform;
using Microsoft.Win32.SafeHandles;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class PasswordSessionTests(ServiceFixture service)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pending_request_cannot_unlock_a_password_set_by_another_session(bool initiallyProtected)
    {
        Assert.SkipWhen(TestPlace.Installed, "Only the isolated agent may change its password.");
        Assert.SkipUnless(service.Hello.IsAdmin, "Changing the program password requires an administrator.");
        var json = IpcJsonContext.Default;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        var token = limit.Token;
        Task<OkResult> SetPassword(string? value) => service.RequestAsync(PipeProtocol.Methods.PasswordSet,
            new PasswordRequest { Password = value }, json.PasswordRequest, json.OkResult);
        await using var other = await ServiceClient.ConnectAsync(null, TimeSpan.FromSeconds(10), token);
        var hello = await other.RequestAsync(PipeProtocol.Methods.Hello,
            new HelloRequest { Protocol = PipeProtocol.Version, ClientVersion = CustosInfo.Version }, json.HelloRequest, json.HelloResult, token);
        Assert.True(hello.IsAdmin);
        string folder = TestPlace.NewFolder("password-session");
        Task<RestoreListResult> Scan() => other.RequestAsync(PipeProtocol.Methods.RestoreList,
            new RestoreListRequest { Folder = folder }, json.RestoreListRequest, json.RestoreListResult, token);
        try
        {
            if (initiallyProtected)
            {
                string password = Guid.NewGuid().ToString("N");
                Assert.True((await SetPassword(password)).Ok);
                Assert.True((await other.RequestAsync(PipeProtocol.Methods.PasswordUnlock, new PasswordRequest { Password = password },
                    json.PasswordRequest, json.OkResult, token)).Ok);
            }

            // A FIFO lets us pause the scan after the permission check, without a clock-based race.
            string manifest = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "set")).FullName, SetManifest.FileName);
            Assert.Equal(0, Tool.Run("mkfifo", [manifest]).ExitCode);
            var pending = Scan();
            SafeFileHandle? writer = null;
            const int nonBlocking = 0x800, writeOnly = 1, readWrite = 2;
            try
            {
                await Waiting.Until(() =>
                {
                    // O_WRONLY | O_NONBLOCK succeeds only when there is a reader.
                    writer?.Dispose();
                    writer = Native.open(manifest, writeOnly | nonBlocking | Native.NoFollow | Native.CloseOnExec);
                    return !writer.IsInvalid || pending.IsCompleted;
                }, "the authorized scan to open the manifest");
                Assert.False(pending.IsCompleted);
                Assert.True((await SetPassword(Guid.NewGuid().ToString("N"))).Ok);
            }
            finally
            {
                // Wake a reader even if waiting for the writer timed out.
                using var release = Native.open(manifest, readWrite | nonBlocking | Native.NoFollow | Native.CloseOnExec);
                File.Delete(manifest);
                writer?.Dispose();
            }
            Assert.Empty((await pending.WaitAsync(TimeSpan.FromSeconds(10), token)).Sets);
            var state = await other.RequestAsync(PipeProtocol.Methods.PasswordState, EmptyRequest.Instance,
                json.EmptyRequest, json.PasswordStateResult, token);
            Assert.True(state.Set);
            Assert.False(state.Unlocked);
            var refusal = await Assert.ThrowsAsync<ServiceRequestException>(Scan);
            Assert.Equal(PipeProtocol.Errors.PasswordRequired, refusal.Code);
            Assert.True((await service.RequestAsync(PipeProtocol.Methods.PasswordState, EmptyRequest.Instance,
                json.EmptyRequest, json.PasswordStateResult)).Unlocked);
        }
        finally
        {
            Assert.True((await SetPassword(null)).Ok);
        }
    }
}
