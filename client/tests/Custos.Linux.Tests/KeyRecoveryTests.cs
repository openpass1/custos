using System.Security.Cryptography;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Service;
using Custos.Service.Agent;
using Custos.Service.Platform;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

public sealed class KeyRecoveryTests
{
    [Fact]
    public void A_read_never_initialises_a_missing_key_and_recovery_does_not_need_a_password_reset()
    {
        string directory = TestPlace.NewFolder("missing-key");
        var first = new KeyFileProtector(directory);
        byte[] secret = first.Protect("stored password"u8.ToArray());
        string key = Path.Combine(directory, "credentials.key");
        File.Move(key, key + ".saved");

        var next = new KeyFileProtector(directory);
        Assert.Throws<CryptographicException>(() => next.Unprotect(secret));
        Assert.Throws<CryptographicException>(() => next.Protect([1]));
        Assert.False(File.Exists(key));

        File.Move(key + ".saved", key);
        File.SetUnixFileMode(key, UnixFileMode.UserRead);
        Assert.Equal("stored password"u8.ToArray(), next.Unprotect(secret));
    }

    [Theory]
    [InlineData("agent.key")]
    [InlineData("server.json")]
    [InlineData("credentials.json.bak")]
    [InlineData("application-profiles.bin")]
    [InlineData("application-presets/test.bin")]
    [InlineData("applications/test.bin")]
    [InlineData("helper-v2/test.connection")]
    public void A_first_write_cannot_replace_the_key_of_an_existing_installation(string evidence)
    {
        string directory = TestPlace.NewFolder("saved-state");
        string path = Path.Combine(directory, evidence);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "existing");
        Assert.Throws<CryptographicException>(() => new KeyFileProtector(directory).Protect([1]));
        Assert.False(File.Exists(Path.Combine(directory, "credentials.key")));
        Assert.Equal("existing", File.ReadAllText(path));
    }
}

// This case needs a fresh process. The service deliberately caches the key for its lifetime.
public sealed class KeyRecoveryLabTests
{
    [Fact]
    public async Task Service_keeps_local_jobs_but_cannot_replace_a_binding_while_the_key_is_unavailable()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_KEY_RECOVERY_LAB") == "1", "Requires a fresh service process.");
        Assert.False(TestPlace.Installed);
        Assert.Equal(Path.Combine(TestPlace.Data, "config"), DataFolders.Config);
        Assert.False(Directory.Exists(DataFolders.Config));
        var token = TestContext.Current.CancellationToken;
        using var panel = new FakeMonitorServer();
        var setup = new KeyFileProtector(DataFolders.Config);
        var original = new LinkStore(DataFolders.Config, setup);
        Assert.True(original.Load());
        string fingerprint = MonitorCrypto.Fingerprint(original.AgentKey);
        string id = Guid.NewGuid().ToString();
        original.Update(state =>
        {
            state.AgentId = id;
            state.Status = ServerLinkStates.Approved;
            state.ServerPublicKey = MonitorCrypto.PublicPem(panel.ServerKey);
            state.RegistrationCodeDpapi = original.ProtectCode(panel.Code);
        });
        var config = new ConfigStore(DataFolders.Config, setup);
        config.Load();
        config.SaveSettings(new AgentSettings { CheckUpdates = false, AllowRemoteEdit = false });
        config.SetServerUrl(FakeMonitorServer.Url);
        var account = config.SaveCredential(new Credential { Kind = CredentialKinds.ArchivePassword, User = "lab" }, "original");
        string[] names = [LinkStore.KeyFileName, LinkStore.FileName, ConfigStore.CredentialsFileName];
        var files = names.ToDictionary(n => Path.Combine(DataFolders.Config, n), n => File.ReadAllBytes(Path.Combine(DataFolders.Config, n)));
        string saved = Path.Combine(TestPlace.Root, "saved-key");
        File.Move(KeyFileProtector.KeyFile, saved);

        using (var service = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance)
        {
            TestMonitorClient = new MonitorClient(panel),
        })
        {
            await service.StartAsync(token);
            try
            {
                await service.Ready.WaitAsync(token);
                var snapshot = service.GetSnapshot();
                Assert.Equal(ServerLinkStates.Offline, snapshot.Server.State);
                Assert.Contains(LinkStore.KeyFileName, snapshot.Server.Detail, StringComparison.Ordinal);
                Assert.Null(snapshot.Server.AgentFingerprint);
                Assert.Throws<AgentRequestException>(() => service.ResetServer("local"));
                Assert.Throws<AgentRequestException>(() => service.ConnectServer(FakeMonitorServer.Url, panel.Code, "local"));
                snapshot.Settings.AllowRemoteEdit = true;
                Assert.Throws<AgentRequestException>(() => service.SaveSettings(snapshot.Settings, "local", isAdmin: true));

                var (source, destination) = ServiceTests.Folders("local-only");
                var task = ServiceTests.NewTask("Offline", source, destination);
                var savedTask = service.SaveTask(new TaskSaveRequest { Task = task }, "local", null);
                Assert.True(service.RunTask(new TaskRequest { TaskId = savedTask.Id }, "local").Ok);
                await Waiting.Until(() => service.GetSnapshot().States.Single(s => s.TaskId == savedTask.Id).LastRun?.Status is not null, "local copy");
                Assert.Equal(RunStatuses.Success, service.GetSnapshot().States.Single(s => s.TaskId == savedTask.Id).LastRun!.Status);
                Assert.Single(Directory.GetFiles(destination, "a.txt", SearchOption.AllDirectories));
            }
            finally
            {
                await service.StopAsync(token);
            }
        }

        Assert.Empty(panel.Requests);
        Assert.False(File.Exists(KeyFileProtector.KeyFile));
        foreach (var (path, before) in files)
        {
            Assert.Equal(before, File.ReadAllBytes(path));
        }

        File.Move(saved, KeyFileProtector.KeyFile);
        var recovered = new LinkStore(DataFolders.Config, new KeyFileProtector());
        Assert.True(recovered.Load(expectBinding: true));
        Assert.Equal(fingerprint, MonitorCrypto.Fingerprint(recovered.AgentKey));
        Assert.Equal(id, recovered.Get().AgentId);
        Assert.Equal(panel.Code, recovered.GetCode());
        var reloaded = new ConfigStore(DataFolders.Config, new KeyFileProtector());
        reloaded.Load();
        Assert.Equal("original", reloaded.GetPassword(account.Id));
    }
}
