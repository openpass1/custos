using System.Threading.Channels;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static async Task<int> TestTaskAsync(string[] args)
    {
        if (args is ["-h" or "--help"])
        {
            return Done(LinuxStrings.CliTestHelp);
        }

        bool statusOnly = args is ["--status", ..];
        if (statusOnly)
        {
            args = args[1..];
        }
        bool preview = args is ["--preview", ..];
        string name = string.Join(' ', preview ? args[1..] : args).Trim();
        if (name.Length == 0)
        {
            return Fail(LinuxStrings.CliTestHelp);
        }

        var changes = Channel.CreateBounded<AgentSnapshot>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        void OnEvent(PipeMessage message)
        {
            if (message.Event == PipeProtocol.Events.AgentChanged)
            {
                changes.Writer.TryWrite(message.GetData(IpcJsonContext.Default.AgentSnapshot));
            }
        }

        await using var session = await Session.OpenAsync(statusOnly ? null : OnEvent).ConfigureAwait(false);
        if (preview && !session.Hello.IsAdmin)
        {
            return Fail(LinuxStrings.CliForbidden);
        }
        var snapshot = await session.SnapshotAsync().ConfigureAwait(false);
        var task = FindTask(snapshot, name);

        using var interrupt = new CancellationTokenSource();
        void Detach(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            interrupt.Cancel();
        }

        Console.CancelKeyPress += Detach;
        try
        {
            if (!statusOnly)
            {
                var response = await WithProgramPasswordAsync(session, () => session.RequestAsync(PipeProtocol.Methods.TaskTest, new TaskRequest { TaskId = task.Id },
                    IpcJsonContext.Default.TaskRequest, IpcJsonContext.Default.OkResult, cancellationToken: interrupt.Token)).ConfigureAwait(false);
                if (!response.Ok)
                {
                    return Fail(response.Message ?? LinuxStrings.CliTestNotStarted);
                }

                // QueueTaskTest replaces the previous result before acknowledging. The fresh snapshot also covers
                // a small check that finished before this command began waiting for events.
                snapshot = await session.SnapshotAsync(interrupt.Token).ConfigureAwait(false);
            }

            Console.WriteLine(LinuxStrings.Format(LinuxStrings.CliTestTask, Terminal(task.Name)));
            string? lastMessage = null;
            while (true)
            {
                if (snapshot.Tasks.FirstOrDefault(t => t.Id == task.Id)?.Revision != task.Revision)
                {
                    return Fail(LinuxStrings.CliTestTaskChanged);
                }

                var volume = snapshot.States.FirstOrDefault(s => s.TaskId == task.Id)?.SourceVolume;
                if (volume is { Queued: false, Checking: false, PathCheck: { } check })
                {
                    TaskPreviewResult? details = null;
                    if (preview)
                    {
                        if (check.Preview is not { } summary)
                        {
                            return Fail(Messages.SelectionExpired);
                        }
                        var request = new TaskPreviewRequest(task.Id, task.Revision, summary.Id);
                        details = await WithProgramPasswordAsync(session, () => session.RequestAsync(PipeProtocol.Methods.TaskPreview, request,
                            IpcJsonContext.Default.TaskPreviewRequest, IpcJsonContext.Default.TaskPreviewResult, cancellationToken: interrupt.Token)).ConfigureAwait(false);
                    }
                    int result = ShowPathCheck(task, check);
                    if (details is not null)
                    {
                        Console.WriteLine(details.Text);
                        if (task.Id.Length == 36 && Guid.TryParseExact(task.Id, "D", out var id) && id != Guid.Empty)
                        {
                            Console.WriteLine(LinuxStrings.Format(LinuxStrings.CliTestRestore, id));
                        }
                    }
                    else if (BackupForecast.MixedCaptureWarning(task) is { } warning)
                    {
                        Console.WriteLine(warning);
                    }
                    return result;
                }

                string message = volume switch
                {
                    { Queued: true } => LinuxStrings.CliTestQueued,
                    { Checking: true, Bytes: { } bytes } => LinuxStrings.Format(LinuxStrings.CliTestCheckingSize, Sizes.Format(bytes)),
                    { Checking: true } => LinuxStrings.CliTestChecking,
                    _ => LinuxStrings.CliTestNoResult,
                };
                if (lastMessage != message)
                {
                    Console.WriteLine(message);
                    lastMessage = message;
                }

                if (statusOnly || volume is not ({ Queued: true } or { Checking: true }))
                {
                    return 3;
                }

                // A late event from the previous check must not replace the state we just requested.
                var version = snapshot.Version;
                do
                {
                    var next = changes.Reader.ReadAsync(interrupt.Token).AsTask();
                    if (await Task.WhenAny(next, session.Completion).ConfigureAwait(false) != next)
                    {
                        return Fail(LinuxStrings.CliServiceDown);
                    }

                    snapshot = await next.ConfigureAwait(false);
                }
                while (snapshot.Version <= version);
            }
        }
        catch (OperationCanceledException) when (interrupt.IsCancellationRequested)
        {
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= Detach;
            changes.Writer.TryComplete();
        }
    }

    private static int ShowPathCheck(TaskDefinition task, PathCheckInfo check)
    {
        Console.WriteLine(LinuxStrings.Format(LinuxStrings.CliTestChecked, Time(check.CheckedAt)));
        Console.WriteLine(Messages.Format(check.Incomplete ? Messages.PathCheckPartial : Messages.PathCheckFinished, check.Issues));
        if (check.UnresolvedIssues > 0)
        {
            Console.WriteLine(LinuxStrings.Format(LinuxStrings.CliTestUnresolved, check.UnresolvedIssues));
        }

        bool canShorten = task.Layout.ShortenIncompatiblePaths && task.BackupType != BackupTypes.Mirror && task.Archive.Format == ArchiveFormats.None;
        if (canShorten && check.Issues > check.UnresolvedIssues)
        {
            Console.WriteLine(LinuxStrings.Format(LinuxStrings.CliTestCanShorten, check.Issues - check.UnresolvedIssues));
        }

        foreach (string destination in check.Destinations)
        {
            Console.WriteLine("  " + Terminal(destination));
        }

        if (check.ReportPath is { Length: > 0 } path)
        {
            Console.WriteLine(LinuxStrings.Format(LinuxStrings.CliTestReport, path));
        }

        return check.CheckFailed || check.Incomplete || check.UnresolvedIssues > 0 || (check.Issues > 0 && !canShorten) ? 2 : 0;
    }
}
