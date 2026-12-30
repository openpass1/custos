using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;

// Run through the installed x86 service, including token impersonation, the NTFS writer and restoration.
internal static class InstalledBackupCheck
{
    private static readonly IpcJsonContext Json = IpcJsonContext.Default;

    internal static async Task RunAsync()
    {
        await CheckAsync(archive: false);
        await CheckAsync(archive: true);
    }

    private static async Task CheckAsync(bool archive)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        CancellationToken cancel = limit.Token;
        await using var client = await ServiceClient.ConnectAsync(null, TimeSpan.FromSeconds(15), cancel);
        var hello = await client.RequestAsync(PipeProtocol.Methods.Hello,
            new HelloRequest { Protocol = PipeProtocol.Version, ClientVersion = CustosInfo.Version }, Json.HelloRequest, Json.HelloResult, cancel);
        if (!CustosEdition.IsLegacy || !hello.IsAdmin)
            throw new InvalidOperationException("The installed Legacy service must accept an administrator's connection.");

        string root = Path.Combine(Path.GetTempPath(), "custos-legacy-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "source"), restored = Path.Combine(root, "restored");
        string destination = archive ? Path.Combine(root, "archives") : Path.Combine(root, new string('d', 130), new string('e', 130));
        string fullName = archive ? "locked.pdf" : new string('a', 251) + ".pdf";
        string firstName = archive ? "readme.txt" : SetManifest.FileName;
        bool requireVss = Environment.GetEnvironmentVariable("CUSTOS_REQUIRE_VSS") == "1";
        const string original = "reserved-name contents", changed = "reserved-name CONTENTS";
        const string longContents = "255-character file", untouched = "pre-existing file";
        var definition = new TaskDefinition
        {
            Name = "Legacy path check " + Path.GetFileName(root),
            Schedule = new ScheduleOptions { Type = ScheduleTypes.Manual },
            Sources = [new TaskSource { Path = source }], Destinations = [new TaskDestination { Path = destination }],
            BackupType = archive ? BackupTypes.Differential : BackupTypes.Incremental,
            Archive = new ArchiveOptions { Format = archive ? ArchiveFormats.SevenZip : ArchiveFormats.None, Level = 5 },
            Layout = new LayoutOptions { NameTemplate = "set", SeparateFolders = true, KeepTopDir = false, ShortenIncompatiblePaths = !archive },
            Vss = new VssOptions { Enabled = requireVss, OnFailure = VssFailureActions.Abort }, Verify = new VerifyOptions { EveryRuns = 1 },
        };
        bool saved = false;
        string? activeRestore = null;
        try
        {
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(destination);
            string input = Path.Combine(source, firstName);
            File.WriteAllText(input, original);
            var stamp = File.GetLastWriteTimeUtc(input);
            long size = new FileInfo(input).Length;
            File.WriteAllText(Path.Combine(source, fullName), longContents);
            File.WriteAllText(Path.Combine(source, "excluded.tmp"), "not part of the backup");

            var task = (await client.RequestAsync(PipeProtocol.Methods.TaskSave, new TaskSaveRequest { Task = definition },
                Json.TaskSaveRequest, Json.TaskSaveResult, cancel)).Task;
            saved = true;
            var request = new TaskRequest { TaskId = task.Id };
            if (!archive)
            {
                Accept(await client.RequestAsync(PipeProtocol.Methods.TaskTest, request, Json.TaskRequest, Json.OkResult, cancel));
                var volume = await WaitForAsync("path check", async () =>
                {
                    var snapshot = await client.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance, Json.EmptyRequest, Json.AgentSnapshot, cancel);
                    return snapshot.States.Single(s => s.TaskId == task.Id).SourceVolume is { Checking: false, Queued: false, PathCheck: not null } ready ? ready : null;
                }, cancel);
                long expectedBytes = new FileInfo(Path.Combine(source, firstName)).Length + new FileInfo(Path.Combine(source, fullName)).Length;
                if (volume.Bytes != expectedBytes || volume.PathCheck is not { Issues: > 0, UnresolvedIssues: 0, CheckFailed: false, ReportPath: { } report }
                    || !File.Exists(report))
                    throw new InvalidOperationException($"Unexpected preflight: bytes={volume.Bytes}, conflicts={volume.PathCheck?.Issues}, unresolved={volume.PathCheck?.UnresolvedIssues}, report={volume.PathCheck?.ReportPath}.");
            }

            var historyQuery = new HistoryRequest { TaskId = task.Id };
            var before = await client.RequestAsync(PipeProtocol.Methods.HistoryGet, historyQuery, Json.HistoryRequest, Json.HistoryResult, cancel);
            if (before.Runs.Count != 0 || SetCatalog.Scan(destination, task.Id).Count != 0)
                throw new InvalidOperationException("Testing the saved task started a backup or published a set.");
            // On the hosted runner the x86 service must use the 64-bit WMI provider. A live read would fail.
            using var locked = requireVss ? File.Open(Path.Combine(source, fullName), FileMode.Open, FileAccess.Read, FileShare.None) : null;
            async Task<RunRecord> BackupAsync(string? previous)
            {
                Accept(await client.RequestAsync(PipeProtocol.Methods.TaskRun, request, Json.TaskRequest, Json.OkResult, cancel));
                var completed = await WaitForAsync("backup", async () =>
                {
                    var history = await client.RequestAsync(PipeProtocol.Methods.HistoryGet, historyQuery, Json.HistoryRequest, Json.HistoryResult, cancel);
                    return history.Runs.SingleOrDefault(r => r.FinishedAt is not null && r.RunId != previous);
                }, cancel);
                if (completed.Status != RunStatuses.Success || completed.Verify is not { Ok: true, Scope: VerifyScopes.New, SetsChecked: 1 })
                {
                    var journal = await client.RequestAsync(PipeProtocol.Methods.RunLog, new RunLogRequest { RunId = completed.RunId },
                        Json.RunLogRequest, Json.RunLogResult, cancel);
                    foreach (var line in journal.Lines)
                        Console.Error.WriteLine($"{line.Level}: {line.Text}");
                    throw new InvalidOperationException($"Legacy backup {completed.RunId}: {completed.Status}, verified={completed.Verify?.Ok}, scope={completed.Verify?.Scope}, sets={completed.Verify?.SetsChecked}. {completed.ErrorMessage}");
                }
                // A history row can finish just before the service releases the task for its next run.
                await WaitForAsync("runner idle", async () =>
                {
                    var state = await client.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance, Json.EmptyRequest, Json.AgentSnapshot, cancel);
                    return state.Current?.TaskId != task.Id && !state.Queue.Any(q => q.TaskId == task.Id) ? state : null;
                }, cancel);
                return completed;
            }

            Task<RestoreListResult> ListAsync() => client.RequestAsync(PipeProtocol.Methods.RestoreList,
                new RestoreListRequest { TaskId = task.Id }, Json.RestoreListRequest, Json.RestoreListResult, cancel);
            var run = await BackupAsync(null);
            var list = await ListAsync();
            var set = list.Sets.Single(s => s.Header.RunId == run.RunId);
            string destinationId = task.Destinations.Single().Id;
            if (run.BackupType != BackupTypes.Full || run.FilesProcessed != 2 || set.Header.BackupType != BackupTypes.Full
                || set.Header.SetFileCount != 2 || set.DestinationId != destinationId)
                throw new InvalidOperationException("The first Legacy backup must store both files in a full set.");
            if (archive)
            {
                if (set.Storage != ArchiveFormats.SevenZip || !File.Exists(set.Location))
                    throw new InvalidOperationException("The locked file must be stored in a 7z archive.");
            }
            else
            {
                using var stream = File.OpenRead(Path.Combine(set.Location, SetManifest.FileName));
                var files = SetManifest.ReadFiles(stream);
                var reserved = files.Single(f => f.Path == SetManifest.FileName);
                if (set.Header.FormatVersion != SetManifestHeader.MappedPathsVersion || reserved.PhysicalPath is not { } alias || alias == SetManifest.FileName
                    || File.ReadAllText(Path.Combine(set.Location, alias)) != original || !File.Exists(Path.Combine(set.Location, fullName)))
                    throw new InvalidOperationException("The v2 set must map the reserved name and retain the legal 255-character name.");
            }
            string baseFile = archive ? set.Location : Path.Combine(set.Location, SetManifest.FileName);
            byte[] baseBytes = File.ReadAllBytes(baseFile);
            File.WriteAllText(input, changed);
            File.SetLastWriteTimeUtc(input, stamp);
            if (File.GetLastWriteTimeUtc(input) != stamp || new FileInfo(input).Length != size)
                throw new InvalidOperationException("The two source versions must have identical size and timestamp.");
            var next = await BackupAsync(run.RunId);
            list = await ListAsync();
            var first = list.Sets.Single(s => s.Header.RunId == run.RunId);
            var second = list.Sets.Single(s => s.Header.RunId == next.RunId);
            if (list.Sets.Count != 2 || first.Location != set.Location || first.Location == second.Location
                || first.DestinationId != destinationId || second.DestinationId != destinationId
                || first.Storage != set.Storage || second.Storage != set.Storage
                || !File.ReadAllBytes(baseFile).SequenceEqual(baseBytes) || first.IsIncomplete || second.IsIncomplete
                || next.BackupType != task.BackupType || next.FilesProcessed != 1 || second.Header.BackupType != task.BackupType
                || second.Header.ParentFullRunId != run.RunId || second.Header.PreviousRunId != (archive ? null : run.RunId)
                || second.Header.FileCount != 2 || second.Header.SetFileCount != 1)
                throw new InvalidOperationException($"Expected a preserved full set and one changed file in the {task.BackupType} set.");

            // Neither date may use a live copy of the changed file. The other input stays locked for VSS.
            File.Move(input, Path.Combine(root, "offline.txt"));
            async Task RestoreAsync(RestoreSetInfo point, string target, string expected)
            {
                Directory.CreateDirectory(target);
                string sentinel = Path.Combine(target, SetManifest.FileName + BackupEngine.TempSuffix);
                File.WriteAllText(sentinel, untouched);
                var started = await client.RequestAsync(PipeProtocol.Methods.RestoreStart, new RestoreStartRequest
                {
                    TaskId = task.Id, Location = point.Location, SetRunId = point.Header.RunId,
                    DestinationId = point.DestinationId, TargetFolder = target, Existing = RestoreExisting.Skip,
                }, Json.RestoreStartRequest, Json.RestoreStartResult, cancel);
                if (!started.Ok || string.IsNullOrWhiteSpace(started.JobId))
                    throw new InvalidOperationException($"Legacy restore was not accepted for {point.Header.RunId}.");
                activeRestore = started.JobId;
                var result = await WaitForAsync("restore", async () =>
                {
                    var status = await client.RequestAsync(PipeProtocol.Methods.RestoreStatus, EmptyRequest.Instance, Json.EmptyRequest, Json.RestoreStatusResult, cancel);
                    return status.JobId == started.JobId && !status.Running ? status.Result : null;
                }, cancel);
                activeRestore = null;
                if (result is not { Status: RunStatuses.Success, FilesRestored: 2, FilesSkipped: 0, FilesFailed: 0, SourceIncomplete: false }
                    || File.ReadAllText(Path.Combine(target, firstName)) != expected || File.ReadAllText(Path.Combine(target, fullName)) != longContents
                    || File.ReadAllText(sentinel) != untouched || File.Exists(Path.Combine(target, "excluded.tmp")))
                    throw new InvalidOperationException($"Legacy restore {started.JobId} failed to preserve the original tree: {result.ErrorMessage}");
                Console.WriteLine($"Legacy service verified {point.Storage} {point.Header.BackupType} backup {point.Header.RunId}, VSS={requireVss}, manifest v{point.Header.FormatVersion} and restore {started.JobId}.");
            }
            await RestoreAsync(first, restored, original);
            await RestoreAsync(second, Path.Combine(root, "restored-next"), changed);
            if (requireVss)
            {
                string pending = Path.Combine(CustosInfo.DataDirectory, "db", "shadow-copies.txt");
                if (!File.Exists(pending) || File.ReadLines(pending).Any(line => !string.IsNullOrWhiteSpace(line)))
                    throw new InvalidOperationException("Expected a VSS journal with no outstanding shadow copies.");
            }
        }
        finally
        {
            try
            {
                if (saved)
                    await RemoveFixtureAsync(client, definition.Id, activeRestore);
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task RemoveFixtureAsync(ServiceClient client, string taskId, string? activeRestore)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancel = cleanup.Token;
        if (activeRestore is not null)
        {
            await client.RequestAsync(PipeProtocol.Methods.RestoreStop, new RestoreStopRequest { JobId = activeRestore }, Json.RestoreStopRequest, Json.OkResult, cancel);
            await WaitForAsync("restore stop", async () =>
            {
                var status = await client.RequestAsync(PipeProtocol.Methods.RestoreStatus, EmptyRequest.Instance, Json.EmptyRequest, Json.RestoreStatusResult, cancel);
                return status.JobId != activeRestore || !status.Running ? status : null;
            }, cancel);
        }
        var state = await client.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance, Json.EmptyRequest, Json.AgentSnapshot, cancel);
        if (state.Current?.TaskId == taskId || state.Queue.Any(q => q.TaskId == taskId))
        {
            await client.RequestAsync(PipeProtocol.Methods.RunStop, new RunControlRequest { TaskId = taskId }, Json.RunControlRequest, Json.OkResult, cancel);
            await WaitForAsync("backup stop", async () =>
            {
                var next = await client.RequestAsync(PipeProtocol.Methods.Snapshot, EmptyRequest.Instance, Json.EmptyRequest, Json.AgentSnapshot, cancel);
                return next.Current?.TaskId != taskId && !next.Queue.Any(q => q.TaskId == taskId) ? next : null;
            }, cancel);
        }
        Accept(await client.RequestAsync(PipeProtocol.Methods.TaskDelete, new TaskRequest { TaskId = taskId }, Json.TaskRequest, Json.OkResult, cancel));
    }

    private static void Accept(OkResult result)
    {
        if (!result.Ok)
            throw new InvalidOperationException(result.Message);
    }

    private static async Task<T> WaitForAsync<T>(string phase, Func<Task<T?>> poll, CancellationToken token) where T : class
    {
        Console.WriteLine($"Waiting for Legacy {phase}.");
        while (true)
        {
            if (await poll() is { } result)
                return result;
            await Task.Delay(TimeSpan.FromMilliseconds(250), token);
        }
    }
}
