using System.Globalization;
using System.Text;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Text;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

/// <summary>
/// The command <c>custos</c> of a Linux server: what the window is on Windows, for a terminal. It talks to the service
/// through its socket as the window does, so it shows the same state and may do what the account may do (root and the
/// members of sudo or wheel everything, the others look). The full task editor is on the monitoring site.
/// </summary>
internal static partial class Commands
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    public static async Task<int> RunAsync(string[] args)
    {
        string command = args.Length == 0 ? "help" : args[0].TrimStart('-').ToLowerInvariant();
        string[] rest = args.Length > 1 ? args[1..] : [];
        try
        {
            return command switch
            {
                "status" => await StatusAsync().ConfigureAwait(false),
                "analyze" => await AnalyzeAsync(rest).ConfigureAwait(false),
                "application" => await ApplicationAsync(rest).ConfigureAwait(false),
                "profile" => await ProfileAsync(rest).ConfigureAwait(false),
                "snapshots" => await SnapshotsAsync().ConfigureAwait(false),
                "run" => await RunTaskAsync(rest).ConfigureAwait(false),
                "test" => await TestTaskAsync(rest).ConfigureAwait(false),
                "paths" => await TaskPathsAsync(rest).ConfigureAwait(false),
                "stop" => await StopAsync(rest).ConfigureAwait(false),
                "pause" => await SetPausedAsync(rest, paused: true).ConfigureAwait(false),
                "resume" => await SetPausedAsync(rest, paused: false).ConfigureAwait(false),
                "settings" => await SettingsAsync(rest).ConfigureAwait(false),
                "history" => await HistoryAsync(rest).ConfigureAwait(false),
                "log" when rest is ["--run" or "--help" or "-h" or "help", ..] => await RunLogAsync(rest).ConfigureAwait(false),
                "log" => await LogAsync(rest).ConfigureAwait(false),
                "restore" => await RestoreAsync(rest).ConfigureAwait(false),
                "cloud" => await CloudAsync(rest).ConfigureAwait(false),
                "update" => await UpdateAsync(rest).ConfigureAwait(false),
                "connect" => await ConnectAsync(rest).ConfigureAwait(false),
                "disconnect" when rest.Length == 0 => await DisconnectAsync().ConfigureAwait(false),
                "disconnect" when rest is ["--help"] or ["-h"] or ["help"] => Done(LinuxStrings.CliDisconnectHelp),
                "disconnect" => Fail(LinuxStrings.CliDisconnectHelp),
                "version" or "v" => Version(),
                "help" or "h" or "?" => Help(),
                _ => Fail(LinuxStrings.Format(LinuxStrings.CliUnknownCommand, args[0])),
            };
        }
        catch (TimeoutException)
        {
            return Fail(LinuxStrings.CliServiceDown);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            return Fail(LinuxStrings.Format(LinuxStrings.CliConnectionLost, ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return Fail(ex.Message);
        }
        catch (ServiceRequestException ex)
        {
            return Fail(ex.Code == PipeProtocol.Errors.Forbidden ? LinuxStrings.CliForbidden : ex.Message);
        }
    }

    private static int Help()
    {
        Console.WriteLine(LinuxStrings.Format(LinuxStrings.CliHelp, CustosInfo.Version));
        return 0;
    }

    private static int Version()
    {
        Console.WriteLine(CustosInfo.Version);
        return 0;
    }

    private static async Task<int> StatusAsync()
    {
        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        var state = await session.SnapshotAsync().ConfigureAwait(false);
        var output = new StringBuilder();
        output.AppendLine(LinuxStrings.Format(LinuxStrings.CliStatusService, session.Hello.ServiceVersion, Time(session.Hello.StartedAt)));
        output.AppendLine(LinuxStrings.Format(LinuxStrings.CliStatusSite, Site(state.Server)));
        if (WorkspaceStatus(state.Server) is { } workspace)
        {
            output.AppendLine(workspace);
        }
        output.AppendLine();
        output.AppendLine(state.Tasks.Count == 0 ? LinuxStrings.CliNoTasks : LinuxStrings.CliTasks);
        foreach (var task in state.Tasks)
        {
            var taskState = state.States.FirstOrDefault(s => s.TaskId == task.Id);
            string last = taskState?.LastRun is { } run
                ? $"{Words.Status(run.Status)} {Time(run.StartedAt)}" + (run.ErrorMessage is { Length: > 0 } error ? $" ({Shorten(error, 100)})" : string.Empty)
                : LinuxStrings.CliNever;
            string next = !task.Enabled ? LinuxStrings.CliDisabled
                : taskState?.NextRun is { } at ? Time(at)
                : "—";
            string mark = taskState is { Running: true } ? "▶" : taskState is { Queued: true } ? "…" : task.Enabled ? "•" : "○";
            output.AppendLine(LinuxStrings.Format(LinuxStrings.CliTaskLine, mark, task.Name, last, next));
        }

        if (state.Current is { } current)
        {
            output.AppendLine();
            output.AppendLine(LinuxStrings.Format(current.Paused ? LinuxStrings.CliPaused : LinuxStrings.CliRunning,
                Terminal(current.TaskName), Progress(current.Progress)));
        }

        var problems = state.Snapshots.Where(s => SnapshotStates.IsProblem(s.State) && s.State != SnapshotStates.Unsupported).ToList();
        if (problems.Count > 0)
        {
            output.AppendLine();
            foreach (var problem in problems)
            {
                output.AppendLine(LinuxStrings.Format(LinuxStrings.CliSnapshotWarning, problem.Mount, StateWords(problem.State)));
            }

            output.AppendLine(LinuxStrings.CliSnapshotsMore);
        }

        foreach (string problem in state.Problems.Concat(state.SevenZipProblem is { } sevenZip ? [sevenZip] : []))
        {
            output.AppendLine("! " + problem);
        }

        Console.Write(output.ToString());
        return 0;
    }

    private static async Task<int> SnapshotsAsync()
    {
        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        var state = await session.SnapshotAsync().ConfigureAwait(false);
        if (state.Snapshots.Count == 0)
        {
            Console.WriteLine(LinuxStrings.CliNoSnapshotTasks);
            return 0;
        }

        foreach (var volume in state.Snapshots)
        {
            string where = volume.LogicalVolume is not null ? $"{volume.Mount} ({volume.VolumeGroup}/{volume.LogicalVolume}, {volume.FileSystem})"
                : $"{volume.Mount} ({volume.Device}, {volume.FileSystem})";
            Console.WriteLine($"{where}: {MethodWords(volume.Method)}, {StateWords(volume.State)}");
            if (volume.FreeBytes is { } free)
            {
                Console.WriteLine("  " + LinuxStrings.Format(LinuxStrings.CliSnapshotRoom, Sizes.Format(free),
                    volume.LastUsedBytes is { } used ? Sizes.Format(used) : "—"));
            }

            var names = volume.TaskIds.Select(id => state.Tasks.FirstOrDefault(t => t.Id == id)?.Name ?? id);
            Console.WriteLine("  " + LinuxStrings.Format(LinuxStrings.CliSnapshotTasks, string.Join(", ", names)));
            if (volume.Detail is { } detail)
            {
                Console.WriteLine("  " + detail);
            }

            Console.WriteLine();
        }

        return state.Snapshots.Any(s => SnapshotStates.IsProblem(s.State) && s.State != SnapshotStates.Unsupported) ? 2 : 0;
    }

    private static async Task<int> RunTaskAsync(string[] rest)
    {
        if (rest.Length == 0 || rest is ["--all" or "-a", _, ..])
        {
            return Fail(LinuxStrings.CliRunWhich);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        if (rest[0] is "--all" or "-a")
        {
            var all = await session.RequestAsync(PipeProtocol.Methods.RunAll, EmptyRequest.Instance, IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.OkResult).ConfigureAwait(false);
            return all.Ok ? Done(all.Message ?? LinuxStrings.CliQueued) : Fail(all.Message ?? LinuxStrings.CliNothingQueued);
        }

        var task = await session.FindTaskAsync(string.Join(' ', rest)).ConfigureAwait(false);
        var result = await session.RequestAsync(PipeProtocol.Methods.TaskRun, TaskRequest.ForRun(task, individual: true)!,
            IpcJsonContext.Default.TaskRequest, IpcJsonContext.Default.OkResult).ConfigureAwait(false);
        return result.Ok ? Done(result.Message ?? LinuxStrings.Format(LinuxStrings.CliTaskQueued, task.Name))
            : Fail(result.Message ?? LinuxStrings.CliNothingQueued);
    }

    private static async Task<int> StopAsync(string[] rest)
    {
        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        string? taskId = null;
        if (rest.Length > 0)
        {
            taskId = (await session.FindTaskAsync(string.Join(' ', rest)).ConfigureAwait(false)).Id;
        }

        var result = await session.RequestAsync(PipeProtocol.Methods.RunStop, new RunControlRequest { TaskId = taskId },
            IpcJsonContext.Default.RunControlRequest, IpcJsonContext.Default.OkResult).ConfigureAwait(false);
        return result.Ok ? Done(result.Message ?? LinuxStrings.CliStopping) : Fail(result.Message ?? LinuxStrings.CliNothingToStop);
    }

    private static async Task<int> SetPausedAsync(string[] rest, bool paused)
    {
        if (rest is ["--help" or "-h"])
        {
            return Done(LinuxStrings.CliPauseWhich);
        }

        if (rest.Length == 0 || rest is ["--all" or "-a", ..])
        {
            return Fail(LinuxStrings.CliPauseWhich);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        var task = await session.FindTaskAsync(string.Join(' ', rest)).ConfigureAwait(false);
        var result = await session.RequestAsync(paused ? PipeProtocol.Methods.RunPause : PipeProtocol.Methods.RunResume,
            new RunControlRequest { TaskId = task.Id }, IpcJsonContext.Default.RunControlRequest,
            IpcJsonContext.Default.OkResult).ConfigureAwait(false);
        return result.Ok
            ? Done(Messages.Format(paused ? Messages.RunPaused : Messages.RunResumed, Terminal(task.Name), Terminal(session.Hello.User ?? Environment.UserName)))
            : Fail(result.Message ?? LinuxStrings.CliPauseUnchanged);
    }

    /// <summary>Use the ID when names overlap. All task commands must select the same task.</summary>
    internal static TaskDefinition FindTask(AgentSnapshot snapshot, string text)
    {
        if (snapshot.Tasks.FirstOrDefault(t => string.Equals(t.Id, text, StringComparison.OrdinalIgnoreCase)) is { } byId)
        {
            return byId;
        }

        var matches = snapshot.Tasks.Where(t => string.Equals(t.Name, text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            throw new ServiceRequestException(PipeProtocol.Errors.NotFound, LinuxStrings.Format(LinuxStrings.CliNoSuchTask, text));
        }

        if (matches.Count > 1)
        {
            string choices = string.Join(Environment.NewLine, matches.Select(t => $"  {t.Id}  {t.Name}"));
            throw new ServiceRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.Format(LinuxStrings.CliPathsAmbiguous, text, choices));
        }

        return matches[0];
    }

    private static async Task<int> LogAsync(string[] rest)
    {
        bool follow = rest.Contains("-f") || rest.Contains("--follow");
        int count = 40;
        int n = Array.IndexOf(rest, "-n");
        if (n >= 0 && n + 1 < rest.Length && int.TryParse(rest[n + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int wanted))
        {
            count = Math.Max(1, wanted);
        }

        long lastSeq = -1;
        void Print(IEnumerable<LogLine> lines)
        {
            foreach (var line in lines.Where(l => l.Seq > Interlocked.Read(ref lastSeq)).OrderBy(l => l.Seq))
            {
                Interlocked.Exchange(ref lastSeq, line.Seq);
                string task = line.TaskName is { Length: > 0 } name ? $" [{name}]" : string.Empty;
                string level = line.Level == LogLineLevels.Info ? " " : line.Level == LogLineLevels.Warning ? "!" : "×";
                Console.WriteLine($"{line.Time.ToLocalTime().ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture)} {level}{task} {line.Text}");
            }
        }

        var printLock = new Lock();
        await using var session = await Session.OpenAsync(follow ? message =>
        {
            if (message.Event == PipeProtocol.Events.LogLines)
            {
                var lines = message.GetData(IpcJsonContext.Default.LogResult).Lines;
                lock (printLock)
                {
                    Print(lines);
                }
            }
        }
        : null).ConfigureAwait(false);
        var recent = await session.RequestAsync(PipeProtocol.Methods.LogRecent, EmptyRequest.Instance, IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.LogResult).ConfigureAwait(false);
        lock (printLock)
        {
            Print(recent.Lines.TakeLast(count));
        }

        if (!follow)
        {
            return 0;
        }

        // Until Ctrl+C or the service goes away.
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        await session.Completion.WaitAsync(stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return 0;
    }

    internal static bool TryConnectOptions(string[] rest, out string line, out ServerConnectRequest request)
    {
        request = new();
        int offset = Array.FindIndex(rest, value => value.StartsWith('-'));
        if (offset < 0)
        {
            offset = rest.Length;
        }

        line = string.Join(' ', rest, 0, offset).Trim();
        if (offset == rest.Length)
        {
            return true;
        }

        // Plain reconnects omit every scope. Explicit replacements carry all lists,
        // even when empty, so the daemon can distinguish this CLI from a previous one.
        var roots = request.WorkspaceRoots = [];
        var templates = request.WorkspaceApplications = [];
        var applicationRoots = request.ApplicationRoots = [];
        var sftpTasks = request.WorkspaceSftpTasks = [];
        request.WorkspaceCloud = false;
        request.WorkspaceDatabase = false;
        if (rest[offset] == "--workspace-off" && offset == rest.Length - 1)
        {
            return true;
        }

        for (int i = offset; i < rest.Length; i++)
        {
            if (rest[i] == "--workspace-helper" && request.WorkspaceHelper is null)
            {
                request.WorkspaceHelper = true;
            }
            else if (rest[i] == "--workspace-database" && request.WorkspaceDatabase == false)
            {
                request.WorkspaceDatabase = true;
            }
            else if (rest[i] == "--workspace-cloud" && request.WorkspaceCloud == false)
            {
                request.WorkspaceCloud = true;
            }
            else if (rest[i] == "--workspace-sftp" && i + 1 < rest.Length
                && WorkspaceFiles.ApplicationSelector(rest[i + 1]) is { } task && !sftpTasks.Contains(task))
            {
                sftpTasks.Add(task);
                i++;
            }
            else if (rest[i] == "--workspace-root" && i + 1 < rest.Length && rest[i + 1].StartsWith('/'))
            {
                roots.Add(rest[++i]);
            }
            else if (rest[i] == "--workspace-application" && i + 1 < rest.Length
                && WorkspaceFiles.ApplicationSelector(rest[i + 1]) is { } selector && !templates.Contains(selector))
            {
                templates.Add(selector);
                i++;
            }
            else if (rest[i] == "--application-root" && i + 1 < rest.Length
                && WorkspaceFiles.ValidApplicationRoot(rest[i + 1]) && !applicationRoots.Contains(rest[i + 1]))
            {
                applicationRoots.Add(rest[++i]);
            }
            else
            {
                return false;
            }
        }

        return roots.Count is > 0 and <= 8 && templates.Count <= 8 && applicationRoots.Count <= 8 && sftpTasks.Count <= 8
            && (templates.Count == 0) == (applicationRoots.Count == 0);
    }

    private static async Task<int> ConnectAsync(string[] rest)
    {
        if (rest is ["--help"] or ["-h"] or ["help"])
        {
            return Done(LinuxStrings.CliWorkspaceHelp);
        }

        if (!TryConnectOptions(rest, out string line, out var request))
        {
            return Fail(LinuxStrings.CliWorkspaceHelp);
        }

        if (line.Length == 0)
        {
            return Fail(LinuxStrings.CliConnectWhat);
        }

        if (!RegistrationCode.TrySplitConnection(line, out string url, out string code) || RegistrationCode.TryParse(code, out _) is null)
        {
            return Fail(LinuxStrings.CliConnectBadLine);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        if (!session.Hello.IsAdmin)
        {
            return Fail(LinuxStrings.CliForbidden);
        }

        // An older daemon would ignore the extra permission but still replace its existing folder grant.
        bool database = request.WorkspaceDatabase == true;
        bool applications = request.WorkspaceApplications is { Count: > 0 };
        bool cloud = request.WorkspaceCloud == true;
        bool sftp = request.WorkspaceSftpTasks is { Count: > 0 };
        var support = (await session.SnapshotAsync().ConfigureAwait(false)).Server;
        if (request.WorkspaceRoots is { } requestedRoots)
        {
            if ((database && !support.WorkspaceDatabaseSupported) || (applications && !support.WorkspaceApplicationSupported)
                || (cloud && !support.WorkspaceCloudSupported) || (sftp && !support.WorkspaceSftpSupported))
            {
                return Fail(LinuxStrings.CliWorkspaceNotApplied);
            }

            // Keep the original stamp across a password prompt. The service can guard a first grant or
            // an edit on the same panel. Plain reconnects and switching panels have different semantics.
            if (MonitorClient.HaveSameServerUrl(support.ServerUrl, url) || (support.ServerUrl is null && requestedRoots.Count > 0))
            {
                request.ExpectedWorkspaceChangeStamp = support.WorkspaceChangeStamp;
            }
        }
        request.ServerUrl = url;
        request.Code = code;
        if (request.ExpectedWorkspaceChangeStamp is null)
        {
            request.ExpectedBindingStamp = support.BindingStamp;
        }
        await WithProgramPasswordAsync(session, () => session.RequestAsync(PipeProtocol.Methods.ServerConnect, request,
            IpcJsonContext.Default.ServerConnectRequest, IpcJsonContext.Default.OkResult),
            beforeRetry: request.ExpectedWorkspaceChangeStamp is null && request.ExpectedBindingStamp is null
                ? () => RecheckPanelAsync(session, support) : null).ConfigureAwait(false);

        // The registration goes on in the service: wait a little for its answer.
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        ServerLinkInfo server;
        do
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            server = (await session.SnapshotAsync().ConfigureAwait(false)).Server;
            if (!MonitorClient.HaveSameServerUrl(server.ServerUrl, url))
            {
                return Fail(LinuxStrings.CliPanelChanged);
            }
        }
        while (server.State is ServerLinkStates.Connecting or ServerLinkStates.NoCode && DateTime.UtcNow < until);

        Console.WriteLine(LinuxStrings.Format(LinuxStrings.CliStatusSite, Site(server)));
        if (request.WorkspaceRoots is { } roots && (server.WorkspaceMode !=
            (roots.Count == 0 ? "off" : ServerLinkInfo.GrantedMode(request.WorkspaceHelper == true, database))
            || server.WorkspaceApplicationGranted != applications || server.WorkspaceCloudGranted != cloud
            || server.WorkspaceSftpGranted != sftp))
        {
            return Fail(LinuxStrings.CliWorkspaceNotApplied);
        }
        if (WorkspaceStatus(server) is { } workspace)
        {
            Console.WriteLine(workspace);
        }
        return server.State switch
        {
            ServerLinkStates.Approved => 0,
            ServerLinkStates.Pending => Done(LinuxStrings.CliConnectPending),
            ServerLinkStates.Connecting or ServerLinkStates.Offline => 0,
            _ => 1,
        };
    }

    private static async Task<int> DisconnectAsync()
    {
        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        if (!session.Hello.IsAdmin)
        {
            return Fail(LinuxStrings.CliForbidden);
        }

        var before = (await session.SnapshotAsync().ConfigureAwait(false)).Server;
        var request = new ServerResetRequest { ExpectedBindingStamp = before.BindingStamp };
        var result = await WithProgramPasswordAsync(session, () => session.RequestAsync(PipeProtocol.Methods.ServerReset, request,
            IpcJsonContext.Default.ServerResetRequest, IpcJsonContext.Default.OkResult),
            beforeRetry: request.ExpectedBindingStamp is null ? () => RecheckPanelAsync(session, before) : null).ConfigureAwait(false);
        Console.WriteLine(result.Message ?? LinuxStrings.CliDisconnected);
        return 0;
    }

    // Older daemons cannot guard the write. Still refuse a stale retry after user input.
    private static async Task RecheckPanelAsync(Session session, ServerLinkInfo before)
    {
        var current = (await session.SnapshotAsync().ConfigureAwait(false)).Server;
        if (current.WorkspaceChangeStamp != before.WorkspaceChangeStamp || current.ServerUrl != before.ServerUrl
            || current.AgentId != before.AgentId || current.ServerFingerprint != before.ServerFingerprint || current.HasCode != before.HasCode)
        {
            throw new ServiceRequestException(PipeProtocol.Errors.Conflict, LinuxStrings.CliPanelChanged);
        }
    }

    private static string? WorkspaceStatus(ServerLinkInfo server)
    {
        string? status = server.WorkspaceMode switch
        {
            "folders" => LinuxStrings.CliWorkspaceFolders,
            "helper" => LinuxStrings.CliWorkspaceHelper,
            "database" => LinuxStrings.CliWorkspaceDatabase,
            "helper+database" => LinuxStrings.CliWorkspaceBoth,
            "off" => LinuxStrings.CliWorkspaceOff,
            "suspended" => LinuxStrings.CliWorkspaceSuspended,
            _ => null,
        };
        if (server.WorkspaceApplicationGranted)
        {
            status += " " + LinuxStrings.CliWorkspaceApplication;
        }
        if (server.WorkspaceCloudGranted)
        {
            status += " " + LinuxStrings.CliWorkspaceCloud;
        }
        return server.WorkspaceSftpGranted ? status + " " + LinuxStrings.CliWorkspaceSftp : status;
    }

    private static string Site(ServerLinkInfo server)
    {
        if (server.State == ServerLinkStates.Off)
        {
            return LinuxStrings.CliSiteOff;
        }

        string state = server.State switch
        {
            ServerLinkStates.Approved => LinuxStrings.CliSiteApproved,
            ServerLinkStates.Pending => LinuxStrings.CliSitePending,
            ServerLinkStates.Connecting => LinuxStrings.CliSiteConnecting,
            ServerLinkStates.Offline => LinuxStrings.CliSiteOffline,
            _ => server.State,
        };
        string contact = server.LastContact is { } at ? ", " + LinuxStrings.Format(LinuxStrings.CliSiteContact, Time(at)) : string.Empty;
        string detail = server.Detail is { Length: > 0 } text ? $" ({text})" : string.Empty;
        return $"{server.ServerHost ?? server.ServerUrl}: {state}{contact}{detail}";
    }

    private static string Progress(BackupProgress? progress)
    {
        if (progress is null)
        {
            return string.Empty;
        }

        string text = $"{progress.Phase} {progress.Percent.ToString("0", CultureInfo.InvariantCulture)}%, {progress.FilesDone}/{progress.FilesTotal}";
        return progress.SpeedBps > 0 ? text + ", " + Sizes.FormatSpeed(progress.SpeedBps) : text;
    }

    private static string StateWords(string state) => state switch
    {
        SnapshotStates.Ok => LinuxStrings.CliSnapOk,
        SnapshotStates.LowSpace => LinuxStrings.CliSnapLow,
        SnapshotStates.NoSpace => LinuxStrings.CliSnapNoSpace,
        SnapshotStates.Overflowed => LinuxStrings.CliSnapOverflowed,
        SnapshotStates.Unsupported => LinuxStrings.CliSnapUnsupported,
        _ => state,
    };

    private static string MethodWords(string method) => method switch
    {
        SnapshotMethods.Lvm => "LVM",
        SnapshotMethods.Btrfs => "btrfs",
        SnapshotMethods.Zfs => "ZFS",
        _ => LinuxStrings.CliSnapNone,
    };

    private static string Time(DateTimeOffset time) => time.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture);

    private static string Shorten(string text, int length) => text.Length <= length ? text : text[..length] + "…";

    private static int Done(string message)
    {
        Console.WriteLine(message);
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine("custos: " + message);
        return 1;
    }

    private static async Task<T> WithProgramPasswordAsync<T>(Session session, Func<Task<T>> action, Func<Task>? beforeRetry = null)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ServiceRequestException ex) when (ex.Code == PipeProtocol.Errors.PasswordRequired)
        {
            // The service checks permissions and the password before it runs a protected command.
            if (await UnlockProgramAsync(session).ConfigureAwait(false) is { } refusal)
            {
                throw new ServiceRequestException(ex.Code, refusal);
            }

            if (beforeRetry is not null)
            {
                await beforeRetry().ConfigureAwait(false);
            }
            return await action().ConfigureAwait(false);
        }
    }

    private static async Task<string?> UnlockProgramAsync(Session session)
    {
        var state = await session.RequestAsync(PipeProtocol.Methods.PasswordState, EmptyRequest.Instance,
            IpcJsonContext.Default.EmptyRequest, IpcJsonContext.Default.PasswordStateResult).ConfigureAwait(false);
        if (!state.Set || state.Unlocked)
        {
            return null;
        }

        if (Console.IsInputRedirected)
        {
            return LinuxStrings.CliUpdatePasswordNeedsTerminal;
        }

        string? password = ReadSecret(LinuxStrings.CliUpdatePasswordPrompt, Console.Error);
        if (string.IsNullOrEmpty(password))
        {
            return LinuxStrings.CliUpdatePasswordCancelled;
        }

        var result = await session.RequestAsync(PipeProtocol.Methods.PasswordUnlock, new PasswordRequest { Password = password },
            IpcJsonContext.Default.PasswordRequest, IpcJsonContext.Default.OkResult).ConfigureAwait(false);
        return result.Ok ? null : result.Message ?? Messages.PasswordWrong;
    }

    /// <summary>One connection to the service, greeted.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly ServiceClient _client;

        private Session(ServiceClient client, HelloResult hello)
        {
            _client = client;
            Hello = hello;
        }

        public HelloResult Hello { get; }

        public Task Completion => _client.Completion;

        public static async Task<Session> OpenAsync(Action<PipeMessage>? onEvent = null)
        {
            var client = await ServiceClient.ConnectAsync(onEvent, ConnectTimeout, CancellationToken.None).ConfigureAwait(false);
            try
            {
                var hello = await client.RequestAsync(PipeProtocol.Methods.Hello,
                    new HelloRequest { Protocol = PipeProtocol.Version, ClientVersion = CustosInfo.Version },
                    IpcJsonContext.Default.HelloRequest, IpcJsonContext.Default.HelloResult, CancellationToken.None).WaitAsync(RequestTimeout).ConfigureAwait(false);
                return new Session(client, hello);
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async Task<TResult> RequestAsync<TParams, TResult>(string method, TParams parameters,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TParams> parametersType, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultType,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout ?? RequestTimeout);
            try
            {
                return await _client.RequestAsync(method, parameters, parametersType, resultType, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && limit.IsCancellationRequested)
            {
                throw new TimeoutException();
            }
        }

        public Task<AgentSnapshot> SnapshotAsync(CancellationToken cancellationToken = default) =>
            RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance, IpcJsonContext.Default.EmptyRequest,
                IpcJsonContext.Default.AgentSnapshot, cancellationToken: cancellationToken);

        public async Task<TaskDefinition> FindTaskAsync(string text) => FindTask(await SnapshotAsync().ConfigureAwait(false), text);

        public ValueTask DisposeAsync() => _client.DisposeAsync();
    }
}
