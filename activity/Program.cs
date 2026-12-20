using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;

const string root = @"C:\IdleTest";
const string source = root + @"\source";
const string destination = root + @"\destination";
if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
    || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" || args.Length != 0)
{
    Console.Error.WriteLine("Only for an isolated GitHub-hosted Windows runner. No arguments.");
    return 2;
}

try
{
    foreach (string path in new[] { root, source, destination })
        if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("The lab requires three plain local directories.");

    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var ct = timeout.Token;
    var json = IpcJsonContext.Default;

    // A snapshot pushed by the service may arrive before the reply to tasks.run.
    string? armedTask = null, observedRun = null;
    void Observe(AgentSnapshot snapshot)
    {
        if (snapshot.Current is { Trigger: RunTriggers.Manual } current
            && Volatile.Read(ref armedTask) == current.TaskId
            && Interlocked.CompareExchange(ref observedRun, current.RunId, null) is null)
        {
            Console.WriteLine("ACTIVE");
            Console.Out.Flush();
        }
    }

    await using var ipc = await ServiceClient.ConnectAsync(message =>
    {
        if (message.Event == PipeProtocol.Events.AgentChanged)
            Observe(message.GetData(json.AgentSnapshot));
    }, TimeSpan.FromSeconds(60), ct);
    var hello = await ipc.RequestAsync(PipeProtocol.Methods.Hello,
        new HelloRequest { Protocol = PipeProtocol.Version, ClientVersion = CustosInfo.Version },
        json.HelloRequest, json.HelloResult, ct);
    if (hello.Protocol != PipeProtocol.Version || hello.State != PipeProtocol.ServiceStates.Running)
        throw new InvalidOperationException("Unexpected service protocol or state.");

    Task<AgentSnapshot> Snapshot() => ipc.RequestAsync(PipeProtocol.Methods.Snapshot,
        EmptyRequest.Instance, json.EmptyRequest, json.AgentSnapshot, ct);
    var before = await Snapshot();
    if (before.Tasks is not [var task] || before.States is not [var initial] || initial.TaskId != task.Id
        || !Guid.TryParse(task.Id, out _) || task.Name != "IdleLabBackup" || !task.Enabled
        || task.BackupType != BackupTypes.Full || task.Schedule.Type != ScheduleTypes.Manual
        || task.Sources is not [{ Kind: SourceKinds.Folder, Path: source, CredentialId: null }]
        || task.Destinations is not [{ Kind: DestinationKinds.Local, Path: destination, CredentialId: null }]
        || task.DbServers.Count != 0 || task.Events is not { Pre.Count: 0, Post.Count: 0, After: AfterActions.None }
        || task.Archive.Format != ArchiveFormats.None || task.Vss.Enabled
        || before.Current != null || before.Queue.Count != 0 || initial.Queued || initial.Running)
        throw new InvalidOperationException("Refusing to start anything except the sole idle lab task.");

    Volatile.Write(ref armedTask, task.Id);
    var reply = await ipc.RequestAsync(PipeProtocol.Methods.TaskRun, new TaskRequest { TaskId = task.Id },
        json.TaskRequest, json.OkResult, ct);
    if (!reply.Ok) throw new InvalidOperationException("The service declined the manual start.");

    while (true)
    {
        var snapshot = await Snapshot();
        Observe(snapshot);
        if (snapshot.ConfigRevision != before.ConfigRevision || snapshot.States is not [var state] || state.TaskId != task.Id)
            throw new InvalidOperationException("The lab configuration changed.");
        // Require a new completed run, even if the whole copy finished between two polls.
        if (snapshot.Current is null && !state.Running && !state.Queued
            && state.LastRun is { FinishedAt: not null } run && run.RunId != initial.LastRun?.RunId)
        {
            if (string.IsNullOrEmpty(run.RunId) || run.TaskId != task.Id || run.Trigger != RunTriggers.Manual
                || (Volatile.Read(ref observedRun) is { } seen && run.RunId != seen)
                || run.Status != RunStatuses.Success || run.FilesProcessed <= 0 || run.BytesWritten <= 0)
                throw new InvalidOperationException($"Unexpected run or copy failed: status={run.Status}, files={run.FilesProcessed}, bytes={run.BytesWritten}.");
            Console.WriteLine($"SUCCESS files={run.FilesProcessed} bytes={run.BytesWritten}");
            return 0;
        }
        await Task.Delay(250, ct);
    }
}
catch (Exception error)
{
    Console.Error.WriteLine($"Lab backup failed: {error.GetType().Name}: {error.Message}");
    return 1;
}
