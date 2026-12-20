using System.Diagnostics;
using System.Text;
using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Linux.Cli;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection(ServiceGroup.Name)]
public sealed class RestoreCliTests(ServiceFixture service)
{
    [Fact]
    public async Task The_cli_restores_an_existing_zip_from_a_folder_and_leaves_existing_files_alone()
    {
        var (source, destination) = ServiceTests.Folders("cli-restore");
        var definition = ServiceTests.NewTask("CLI restore", source, destination);
        definition.Archive.Format = ArchiveFormats.Zip;
        var task = await service.SaveAsync(definition);
        var run = await service.RunAsync(task.Id);
        Assert.Equal(RunStatuses.Success, run.Status);

        Assert.Equal(0, await Commands.RunAsync(["restore", "list", "--task", task.Name]));
        Assert.Equal(0, await Commands.RunAsync(["restore", "list", "--from", destination]));

        // No default write location. Explicitly restoring to the originals leaves a newer file alone.
        string existing = Path.Combine(source, "a.txt");
        string missing = Path.Combine(source, "sub/b.txt");
        File.WriteAllText(existing, "current contents");
        File.Delete(missing);
        Assert.Equal(1, await Commands.RunAsync(["restore", "start", "--from", destination, "--set", run.RunId]));
        Assert.False(File.Exists(missing));
        Assert.Equal(0, await Commands.RunAsync(["restore", "start", "--from", destination, "--set", run.RunId, "--original"]));
        Assert.Equal("current contents", File.ReadAllText(existing));
        Assert.Equal(ServiceTests.Content("sub/b.txt"), File.ReadAllText(missing));

        // Two task destinations can have the same visible label, even though they have different ids.
        task.Destinations.Add(new TaskDestination { Path = destination });
        task = await service.SaveAsync(task, task.Revision);
        var list = await service.RequestAsync(PipeProtocol.Methods.RestoreList, new RestoreListRequest { TaskId = task.Id },
            IpcJsonContext.Default.RestoreListRequest, IpcJsonContext.Default.RestoreListResult);
        Assert.Equal(2, list.Sets.Count);
        Assert.Equal(list.Sets[0].Where, list.Sets[1].Where);
        Assert.NotEqual(list.Sets[0].DestinationId, list.Sets[1].DestinationId);

        string target = TestPlace.NewFolder("cli-restored");
        Assert.Equal(1, await Commands.RunAsync(["restore", "start", "--task", task.Id, "--set", run.RunId, "--to", target]));
        Assert.Empty(Directory.GetFileSystemEntries(target));
        Assert.Equal(0, await Commands.RunAsync(["restore", "start", "--task", task.Id, "--set", run.RunId,
            "--destination", task.Destinations[1].Id, "--to", target]));
        Assert.Equal(0, await Commands.RunAsync(["restore", "status"]));
        Assert.Equal(1, await Commands.RunAsync(["restore", "stop"]));
        foreach (string name in ServiceTests.Files)
        {
            string found = Assert.Single(Directory.GetFiles(target, Path.GetFileName(name), SearchOption.AllDirectories));
            Assert.Equal(ServiceTests.Content(name), File.ReadAllText(found));
        }
    }

    [Fact]
    public async Task Redirected_input_unlocks_only_the_archive_and_never_the_program()
    {
        Assert.SkipWhen(TestPlace.Installed, "Only the isolated service may change its program password.");
        Assert.SkipUnless(service.Hello.IsAdmin, "Setting a program password requires an administrator.");
        string archivePassword = Guid.NewGuid().ToString("N");
        string programPassword = Guid.NewGuid().ToString("N");
        var credential = await service.RequestAsync(PipeProtocol.Methods.CredentialSave,
            new CredentialInput { Credential = new Credential { Kind = CredentialKinds.ArchivePassword, User = "archive" }, Password = archivePassword },
            IpcJsonContext.Default.CredentialInput, IpcJsonContext.Default.CredentialSaveResult);
        var (source, destination) = ServiceTests.Folders("cli-protected");
        var task = ServiceTests.NewTask("Protected restore", source, destination);
        task.Archive = new ArchiveOptions { Format = ArchiveFormats.Zip, Encrypt = true, PasswordCredentialId = credential.Credential.Id };
        task = await service.SaveAsync(task);
        var run = await service.RunAsync(task.Id);
        Assert.Equal(RunStatuses.Success, run.Status);
        string target = TestPlace.NewFolder("cli-protected-restore");
        string[] start = ["start", "--set", run.RunId, "--to", target];

        async Task<string> Restore(int expected, params string[] arguments)
        {
            var command = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "custos"))
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (string argument in arguments.Prepend("restore").Append("--from").Append(destination).Append("--password-stdin"))
            {
                command.ArgumentList.Add(argument);
            }
            using var process = Process.Start(command)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var stop = timeout.Token.Register(() => { if (!process.HasExited) { process.Kill(); } });
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            // Even the correct program password on a second line must not unlock the service.
            await process.StandardInput.WriteLineAsync(archivePassword.AsMemory(), timeout.Token);
            await process.StandardInput.WriteLineAsync(programPassword.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            string text = await output + await errors;
            Assert.DoesNotContain(archivePassword, text, StringComparison.Ordinal);
            Assert.DoesNotContain(programPassword, text, StringComparison.Ordinal);
            Assert.Equal(expected, process.ExitCode);
            return text;
        }

        await service.RequestAsync(PipeProtocol.Methods.PasswordSet, new PasswordRequest { Password = programPassword },
            IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult);
        try
        {
            Assert.Contains(LinuxStrings.CliUpdatePasswordNeedsTerminal, await Restore(1, "list"), StringComparison.Ordinal);
            Assert.Contains(LinuxStrings.CliUpdatePasswordNeedsTerminal, await Restore(1, start), StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(target));

            // A real terminal is required for the program password. The task supplies the archive password.
            if (Environment.GetEnvironmentVariable("CUSTOS_RESTORE_TERMINAL_LAB") == "1")
            {
                string interactive = TestPlace.NewFolder("cli-interactive");
                await RestoreInTerminal(task.Id, run.RunId, interactive, programPassword, cancel: true);
                Assert.Empty(Directory.GetFileSystemEntries(interactive));
                await RestoreInTerminal(task.Id, run.RunId, interactive, programPassword, cancel: false);
                string file = Assert.Single(Directory.GetFiles(interactive, "a.txt", SearchOption.AllDirectories));
                Assert.Equal(ServiceTests.Content("a.txt"), File.ReadAllText(file));
            }
        }
        finally
        {
            await service.RequestAsync(PipeProtocol.Methods.PasswordSet, new PasswordRequest(),
                IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult);
        }

        Assert.Contains(run.RunId, await Restore(0, "list"), StringComparison.Ordinal);
        string started = await Restore(0, start);
        var completed = await service.RequestAsync(PipeProtocol.Methods.RestoreStatus, EmptyRequest.Instance,
            IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.RestoreStatusResult);
        Assert.NotNull(completed.JobId);
        Assert.Contains(LinuxStrings.Format(LinuxStrings.CliRestoreJobId, completed.JobId), started, StringComparison.Ordinal);
        string restored = Assert.Single(Directory.GetFiles(target, "a.txt", SearchOption.AllDirectories));
        Assert.Equal(ServiceTests.Content("a.txt"), File.ReadAllText(restored));
    }

    private static async Task RestoreInTerminal(string task, string set, string folder, string password, bool cancel)
    {
        var command = new ProcessStartInfo("script")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList =
            {
                "-qef", "--echo=never", "-c",
                "exec \"$LAB_CLI\" restore start --task \"$LAB_TASK\" --set \"$LAB_SET\" --to \"$LAB_TARGET\"", "/dev/null",
            },
        };
        command.Environment["LAB_CLI"] = Path.Combine(AppContext.BaseDirectory, "custos");
        command.Environment["LAB_TASK"] = task;
        command.Environment["LAB_SET"] = set;
        command.Environment["LAB_TARGET"] = folder;
        using var process = Process.Start(command)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var stop = timeout.Token.Register(() => { if (!process.HasExited) { process.Kill(entireProcessTree: true); } });
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        var prompt = new StringBuilder();
        var buffer = new char[256];
        while (!prompt.ToString().Contains(LinuxStrings.CliUpdatePasswordPrompt, StringComparison.Ordinal))
        {
            int count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), timeout.Token);
            Assert.True(count > 0 && prompt.Length < 8192, "Expected the program password prompt in a terminal.");
            prompt.Append(buffer, 0, count);
        }

        await process.StandardInput.WriteAsync((cancel ? "\u0003" : password + "\r").AsMemory(), timeout.Token);
        await process.StandardInput.FlushAsync(timeout.Token);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        Assert.DoesNotContain(password, await output + await errors, StringComparison.Ordinal);
        Assert.Equal(cancel ? 130 : 0, process.ExitCode);
    }

    [Fact]
    public async Task A_stop_for_another_job_leaves_the_active_restore_running()
    {
        var (source, destination) = ServiceTests.Folders("cli-stop");
        var task = await service.SaveAsync(ServiceTests.NewTask("CLI stop", source, destination));
        var run = await service.RunAsync(task.Id);
        Assert.Equal(RunStatuses.Success, run.Status);

        var list = await service.RequestAsync(PipeProtocol.Methods.RestoreList, new RestoreListRequest { TaskId = task.Id },
            IpcJsonContext.Default.RestoreListRequest, IpcJsonContext.Default.RestoreListResult);
        var set = Assert.Single(list.Sets);
        string first = Assert.Single(Directory.GetFiles(destination, "a.txt", SearchOption.AllDirectories));
        File.Delete(first);
        var made = Tool.Run("mkfifo", [first]);
        Assert.True(made.ExitCode == 0, made.Output);

        Task<RestoreStatusResult> Status() => service.RequestAsync(PipeProtocol.Methods.RestoreStatus, EmptyRequest.Instance,
            IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.RestoreStatusResult);

        // Keep the copied file blocked while another terminal inspects the active job and tries to stop it.
        using (var gate = new FileStream(first, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var started = await service.RequestAsync(PipeProtocol.Methods.RestoreStart,
                new RestoreStartRequest { TaskId = task.Id, Location = set.Location, TargetFolder = TestPlace.NewFolder("cli-stopped") },
                IpcJsonContext.Default.RestoreStartRequest, IpcJsonContext.Default.RestoreStartResult);
            try
            {
                string program = Path.Combine(AppContext.BaseDirectory, "custos");
                var displayed = Tool.Run(program, ["restore", "status"]);
                Assert.Equal(0, displayed.ExitCode);
                Assert.Contains(started.JobId, displayed.Output, StringComparison.Ordinal);

                Assert.Equal(1, await Commands.RunAsync(["restore", "stop", "--job"]));
                Assert.Equal(1, await Commands.RunAsync(["restore", "stop", "--job", ""]));
                Assert.Equal(1, await Commands.RunAsync(["restore", "stop", "--job", started.JobId + "-old"]));
                Assert.Equal(1, await Commands.RunAsync(["restore", "stop", "--job", Guid.NewGuid().ToString("N")]));
                // A Control Panel ID must not be rewritten into a different, matching local ID.
                string dashed = Guid.ParseExact(started.JobId, "N").ToString("D");
                var mismatch = Tool.Run(program, ["restore", "stop", "--job", dashed]);
                Assert.Equal(1, mismatch.ExitCode);
                Assert.Contains(Messages.RestoreNotRunning, mismatch.Output, StringComparison.Ordinal);
                var running = await Status();
                Assert.Equal(started.JobId, running.JobId);
                Assert.True(running.Running);

                Assert.Equal(0, await Commands.RunAsync(["restore", "stop", "--job", started.JobId]));
            }
            finally
            {
                // Wake the reader so the copy loop can observe cancellation.
                gate.WriteByte(0);
            }
        }

        var finished = await ServiceFixture.WaitAsync(Status, status => !status.Running);
        Assert.Equal(RunStatuses.Aborted, finished.Result?.Status);
    }

    [Fact]
    public async Task A_non_administrator_cannot_list_start_read_or_stop_a_restore()
    {
        Assert.SkipWhen(service.Hello.IsAdmin, "This test must run without administrator rights.");
        string folder = TestPlace.NewFolder("cli-restore-denied");
        Assert.Equal(1, await Commands.RunAsync(["restore", "list", "--from", folder]));
        Assert.Equal(1, await Commands.RunAsync(["restore", "start", "--from", folder, "--set", "any-set", "--to", folder]));
        Assert.Equal(1, await Commands.RunAsync(["restore", "status"]));
        Assert.Equal(1, await Commands.RunAsync(["restore", "stop"]));
        Assert.Equal(1, await Commands.RunAsync(["restore", "stop", "--job", Guid.NewGuid().ToString("N")]));

        var deniedStart = await Assert.ThrowsAsync<ServiceRequestException>(() => service.RequestAsync(PipeProtocol.Methods.RestoreStart,
            new RestoreStartRequest { Folder = folder, Location = "any-set", TargetFolder = folder },
            IpcJsonContext.Default.RestoreStartRequest, IpcJsonContext.Default.RestoreStartResult));
        Assert.Equal(PipeProtocol.Errors.Forbidden, deniedStart.Code);
        var deniedStop = await Assert.ThrowsAsync<ServiceRequestException>(() => service.RequestAsync(PipeProtocol.Methods.RestoreStop,
            EmptyRequest.Instance, IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.OkResult));
        Assert.Equal(PipeProtocol.Errors.Forbidden, deniedStop.Code);
    }
}
