using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Tests;
using Custos.Service;
using Custos.Service.Agent;
using Microsoft.Extensions.Logging.Abstractions;

namespace Custos.Linux.Tests;

/// <summary>Disposable unprivileged process. Only the HTTPS transport of the signed panel is simulated.</summary>
public sealed class WorkspaceSftpLabTests
{
    [Fact]
    public async Task SignedChecksUseLocalKeyWithOpenSshAndRefuseHostKeyRotation()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CUSTOS_PANEL_SFTP_LAB") == "1", "Needs its own Linux service and OpenSSH.");
        Assert.False(TestPlace.IsRoot || TestPlace.Installed);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var token = limit.Token;
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        string root = TestPlace.NewFolder("ssh");
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        foreach (string key in new[] { "host", "changed", "account" })
        {
            Disks.Run("/usr/bin/ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", Path.Combine(root, key));
        }
        string trusted = Disks.Run("/usr/bin/ssh-keygen", "-lf", Path.Combine(root, "host.pub")).Split(' ')[1];
        string destination = Path.Combine(root, "test backup");
        string secret = File.ReadAllText(Path.Combine(root, "account"));
        string local = TestPlace.NewFolder("task-root");
        var server = new FakeMonitorServer { Status = "approved" };
        var panel = new WorkspaceLabPanel(server, "sftp", token);
        using var agent = new AgentService(new ServiceInfo(RunMode.Console), new AgentEvents(), NullLogger<AgentService>.Instance)
        {
            TestMonitorClient = new MonitorClient(server),
        };
        socket.Stop();
        await agent.StartAsync(token);
        try
        {
            await agent.Ready.WaitAsync(token);
            var settings = agent.GetSnapshot().Settings;
            settings.CheckUpdates = false;
            settings.AllowRemoteEdit = true;
            agent.SaveSettings(settings, "lab", isAdmin: true);
            var credential = agent.SaveCredential(new CredentialInput
            {
                Credential = new Credential { User = Environment.UserName, Kind = CredentialKinds.Sftp }, Password = secret,
            });
            var target = new TaskDestination
            {
                Kind = DestinationKinds.Sftp, Host = "127.0.0.1", Port = port, Path = destination, CredentialId = credential.Id,
            };
            var task = agent.SaveTask(new TaskSaveRequest { Task = new TaskDefinition
            {
                Name = "SFTP", Enabled = false, Sources = [new() { Path = local }], Destinations = [target],
            } }, "lab", null);
            object Check(int version) => new { action = "check", task_id = task.Id, task_revision = version, destination_id = target.Id };
            agent.ConnectServer(FakeMonitorServer.Url, server.Code, "lab", [local], workspaceSftpTasks: [task.Id]);
            await panel.WaitForGrantAsync();
            Assert.Throws<AgentRequestException>(() => agent.ConnectServer(FakeMonitorServer.Url, server.Code, "old", [local]));
            await ServeAsync(root, port, "host", async () =>
            {
                var list = await panel.SftpAsync(new { action = "list" });
                Assert.Equal(target.Id, Assert.Single(list["targets"]!.AsArray())!["destination_id"]!.GetValue<string>());
                string probe = TaskDefinition.NewId();
                var found = await panel.SftpAsync(Check(task.Revision), probe);
                Assert.Equal(trusted, found["fingerprint"]!.GetValue<string>());
                Assert.Equal("new", found["state"]!.GetValue<string>());
                Assert.False(Directory.Exists(destination));
                var result = await panel.SftpAsync(new
                {
                    action = "confirm", task_id = task.Id, task_revision = task.Revision, destination_id = target.Id,
                    probe_id = probe, fingerprint = trusted,
                });
                Assert.Equal("confirmed", result["state"]!.GetValue<string>());
                Assert.Empty(Directory.GetFileSystemEntries(destination));
                var check = await panel.SftpAsync(Check(task.Revision + 1));
                Assert.Equal("checked", check["state"]!.GetValue<string>());
            }, token);
            await ServeAsync(root, port, "changed", async () =>
            {
                await panel.SftpAsync(Check(task.Revision + 1), error: "sftp_changed");
            }, token);
            var after = agent.GetSnapshot();
            var saved = Assert.Single(after.Tasks);
            Assert.Equal(task.Revision + 1, saved.Revision);
            Assert.Equal(trusted, Assert.Single(saved.Destinations).ServerFingerprint);
            Assert.False(saved.Enabled);
            Assert.Empty(after.Queue);
            Assert.Empty(Directory.GetFileSystemEntries(destination));
            Assert.DoesNotContain(server.Requests, r => r.Body.Contains("PRIVATE KEY", StringComparison.Ordinal));
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
        }
    }

    private static async Task ServeAsync(string root, int port, string key, Func<Task> run, CancellationToken token)
    {
        string config = Path.Combine(root, "sshd.conf");
        // Only this test process can read the fresh account key. No user's authorized_keys file is consulted.
        File.WriteAllText(config, $"""
            Port {port}
            ListenAddress 127.0.0.1
            HostKey {root}/{key}
            PidFile {root}/sshd.pid
            AuthorizedKeysFile {root}/account.pub
            AllowUsers {Environment.UserName}
            PasswordAuthentication no
            AuthenticationMethods publickey
            KbdInteractiveAuthentication no
            UsePAM no
            StrictModes no
            DisableForwarding yes
            PermitTTY no
            Subsystem sftp internal-sftp
            ForceCommand internal-sftp -d {root}
            """ + "\n");
        using var daemon = Process.Start(new ProcessStartInfo("/usr/sbin/sshd")
        {
            UseShellExecute = false, RedirectStandardError = true, ArgumentList = { "-D", "-e", "-f", config },
        })!;
        var diagnostics = daemon.StandardError.ReadToEndAsync(token);
        try
        {
            await Task.Delay(350, token);
            if (daemon.HasExited)
            {
                Assert.Fail(await diagnostics);
            }
            await run();
        }
        finally
        {
            if (!daemon.HasExited)
            {
                daemon.Kill();
            }
            await daemon.WaitForExitAsync(CancellationToken.None);
        }
        if (key == "changed")
        {
            Assert.DoesNotContain("Accepted publickey", await diagnostics, StringComparison.Ordinal);
        }
    }
}
