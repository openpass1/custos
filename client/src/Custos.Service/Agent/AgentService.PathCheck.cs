using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    // All trial writes use the saved destination and run under the same identity as the backup.
    private void PreparePathCheck(SourceVolumeWork work, TaskPathCheck check, PathVariables variables, DateTime now, CancellationToken token)
    {
        var task = work.Task.Clone();
        try
        {
            BackupEngine.CheckSupported(task);
        }
        catch (BackupException ex)
        {
            check.Unavailable(task.Name, ex.Message);
            return;
        }

        string setName = SetNaming.Expand(task.Layout.NameTemplate, task.Name, now, Platform.ComputerName, task.BackupType);
        foreach (var destination in task.Destinations)
        {
            token.ThrowIfCancellationRequested();
            string label = DestinationStores.Label(destination);
            try
            {
                destination.Path = variables.Expand(destination.Path, out string? problem);
                if (problem is not null)
                {
                    check.Unavailable(label, problem);
                    continue;
                }

                if (!DestinationKinds.IsFileSystem(destination.Kind))
                {
                    if (work.Manual)
                    {
                        using var other = Platform.OpenStore(destination);
                        other.Cancellation = token;
                        other.CheckReady();
                        if (!destination.ProtectsFiles)
                        {
                            other.Probe();
                        }
                    }

                    check.Unavailable(label, Messages.PathCheckOtherStore);
                    continue;
                }

                using var store = (LocalStore)Platform.OpenStore(destination);
                store.CheckReady();
                var profile = store.GetPathLimits(probe: work.Probe, refresh: work.Manual, token);
                check.AddDestination(label, store, profile, setName, now);
            }
            catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                check.Unavailable(label, ex.Message);
            }
        }

        if (work.Manual)
        {
            foreach (var remote in task.Sources.Where(source => source.Kind == SourceKinds.Ssh))
            {
                var reply = TestRemote(new RemoteTestRequest { Source = remote }, token);
                if (!reply.Ok)
                {
                    check.Unavailable(BackupEngine.RemoteLabel(remote), reply.Error ?? Messages.PathCheckRemoteFiles);
                }
            }
        }

        foreach (var server in task.DbServers)
        {
            token.ThrowIfCancellationRequested();
            string label = $"{server.Engine} · {server.Host}";
            if (work.Manual)
            {
                var db = TestDatabase(new DbTestRequest { Server = server, TaskName = task.Name, ProfileSid = task.ProfileSid }, task.ProfileSid, token);
                if (!db.Ok)
                {
                    check.Unavailable(label, db.Error ?? Messages.PathCheckUnsupported);
                    continue;
                }
            }

            // The final dump paths and sizes are known only after the actual run.
            check.Unavailable(label, Messages.PathCheckDatabase);
        }
    }

    /// <summary>One metadata walk feeds all targets. Only the first details are held in memory or sent in live events.</summary>
    private sealed class TaskPathCheck : IDisposable
    {
        private const int JournalExamples = 12;
        private readonly TaskDefinition _task;
        private readonly List<TargetCheck> _targets = [];
        private readonly List<(string Level, string Text)> _examples = [];
        private readonly PathCheckInfo _result = new();
        private readonly string _finalPath;
        private readonly string _temporaryPath;
        private StreamWriter? _writer;
        private bool _missingReport;
        private bool _ownsTemporary;

        public TaskPathCheck(TaskDefinition task)
        {
            _task = task;
            // Do not use any caller-supplied path segments. Retain at most the latest complete report per task.
            _finalPath = ReportFile(task.Id);
            _temporaryPath = _finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var stream = new FileStream(_temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                _ownsTemporary = true;
                _writer = new StreamWriter(stream, new UTF8Encoding(true));
                _writer.WriteLine($"{task.Name} · {DateTimeOffset.Now:g}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _missingReport = true;
            }
        }

        private static string ReportFile(string taskId)
        {
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(taskId)));
            return Path.Combine(DataFolders.Journal, $"path-check-{key}.txt");
        }

        public static void DeleteReport(string taskId)
        {
            try
            {
                File.Delete(ReportFile(taskId));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void AddDestination(string label, LocalStore store, DestinationPathProfile profile, string setName, DateTime now)
        {
            bool mirror = _task.BackupType == BackupTypes.Mirror;
            var target = new TargetCheck(label, store.Root, profile.Limits);
            _targets.Add(target);
            _result.Incomplete |= !profile.WriteTested || profile.HasUnconfirmedLimits;
            target.Details = string.Join(" ", profile.Details);
            if (_task.Archive.Format != ArchiveFormats.None)
            {
                string ext = _task.Archive.Format == ArchiveFormats.SevenZip ? ".7z" : ".zip";
                string volume = _task.Archive.Format == ArchiveFormats.SevenZip && _task.Archive.SplitMb > 0 ? ".001" : string.Empty;
                string archive = SetNaming.MakeUnique(SetNaming.TakenNames(store, store.Root), setName) + ext + volume;
                CheckServiceName(target, archive);
                CheckServiceName(target, archive + SetCatalog.PartialSuffix);
                target.CheckSources = false;
                return;
            }

            if (!mirror && _task.Layout.SeparateFolders)
            {
                string folder;
                try
                {
                    var taken = SetNaming.TakenNames(store, store.Root);
                    folder = FilePathMap.UniqueSetName(profile.Limits, store.Root, setName, _task.Layout.ShortenIncompatiblePaths, taken);
                }
                catch (IOException ex)
                {
                    Issue(target, Path.Combine(store.Root, setName), ex.Message, null);
                    target.CheckSources = false;
                    return;
                }
                // The writer omits staging when its extra suffix would hit a limit.
                string stage = folder + SetCatalog.PartialSuffix;
                string selected = store.Worm is null && profile.Limits.Problem(store.Root, stage) is null ? stage : folder;
                CheckServiceName(target, selected);
                target.Root = Path.Combine(store.Root, selected);
            }

            CheckServiceName(target, SetManifest.FileName);
            CheckServiceName(target, BackupEngine.TemporaryNameExample);
            if (!mirror && _task.Layout.SeparateFolders)
            {
                CheckServiceName(target, UnfinishedMarker.FileName);
            }
            if (mirror && _task.MirrorMode == MirrorModes.Safe)
            {
                target.Bin = Path.Combine(store.Root, BackupEngine.MirrorBinName, now.ToString("yyyy-MM-dd HH-mm", CultureInfo.InvariantCulture));
            }
        }

        private void CheckServiceName(TargetCheck target, string relative)
        {
            if (target.Limits.Problem(target.Root, relative) is { } problem)
            {
                Issue(target, Path.Combine(target.Root, relative), problem, null);
            }
        }

        public void Check(string original, string logical, bool directory)
        {
            foreach (var target in _targets)
            {
                if (!target.CheckSources)
                {
                    continue;
                }

                string? reason = FilePathMap.Problem(target.Limits, target.Root, logical, directory);
                if (reason is null && !directory && target.Bin is { } bin)
                {
                    if (target.Limits.Problem(bin, logical) is { } binReason)
                    {
                        reason = $"{BackupEngine.MirrorBinName}: {binReason}";
                    }
                }

                if (reason is null)
                {
                    continue;
                }

                string? proposed = null;
                if (_task.BackupType != BackupTypes.Mirror)
                {
                    try
                    {
                        proposed = FilePathMap.Preview(target.Limits, target.Root, logical, directory);
                    }
                    catch (IOException)
                    {
                        // This root cannot hold even the shortened path.
                    }
                }

                Issue(target, original, reason, proposed);
            }
        }

        private void Issue(TargetCheck target, string path, string reason, string? proposed)
        {
            ++target.Issues;
            ++_result.Issues;
            string line = Messages.Format(Messages.PathCheckIssue, path, target.Label, reason);
            if (!string.IsNullOrEmpty(proposed))
            {
                line += " " + Messages.Format(Messages.PathCheckPreview, proposed);
            }

            bool canAdapt = _task.Layout.ShortenIncompatiblePaths && proposed is not null;
            Detail(line, canAdapt ? LogLineLevels.Info : LogLineLevels.Warning);
        }

        public void Unavailable(string label, string reason)
        {
            _result.Incomplete = true;
            string line = $"{label} · {reason}";
            if (_result.Destinations.Count < JournalExamples)
            {
                _result.Destinations.Add(line);
            }

            Detail(line);
        }

        private void Detail(string line, string level = LogLineLevels.Warning)
        {
            if (_examples.Count < JournalExamples)
            {
                _examples.Add((level, line));
            }

            Write(line);
        }

        private void Write(string line)
        {
            if (_missingReport)
            {
                return;
            }

            try
            {
                _writer?.WriteLine(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _missingReport = true;
            }
        }

        public PathCheckInfo Finish(Action<string, string> log, bool manual)
        {
            _result.CheckedAt = DateTimeOffset.Now;
            foreach (var target in _targets)
            {
                string line = Messages.Format(Messages.PathCheckTarget, target.Label, target.Issues);
                if (target.Details.Length > 0)
                {
                    line += " " + target.Details;
                }

                _result.Destinations.Add(line);
                Write(line);
            }

            try
            {
                _writer?.Dispose();
                _writer = null;
                if (!_missingReport && (manual || _result.Issues > 0 || _result.Incomplete))
                {
                    File.Move(_temporaryPath, _finalPath, overwrite: true);
                    _ownsTemporary = false;
                    _result.ReportPath = _finalPath;
                }
                else if (!_missingReport)
                {
                    File.Delete(_finalPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _missingReport = true;
            }

            if (_missingReport)
            {
                _result.Incomplete = true;
                _result.Destinations.Add(Messages.PathCheckReportFailed);
                log(LogLineLevels.Warning, Messages.PathCheckReportFailed);
            }

            if (manual || _examples.Count != 0)
            {
                foreach (var example in _examples)
                {
                    log(example.Level, example.Text);
                }

                string summary = Messages.Format(_result.Incomplete ? Messages.PathCheckPartial : Messages.PathCheckFinished, _result.Issues);
                log(_result.Incomplete || _result.Issues > 0 ? LogLineLevels.Warning : LogLineLevels.Info, summary);
            }

            return _result;
        }

        public void Dispose()
        {
            try
            {
                _writer?.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            if (_ownsTemporary)
            {
                try
                {
                    File.Delete(_temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        private sealed class TargetCheck(string label, string root, FilePathLimits limits)
        {
            public string Label { get; } = label;
            public string Root { get; set; } = root;
            public FilePathLimits Limits { get; } = limits;
            public string Details { get; set; } = string.Empty;
            public string? Bin { get; set; }
            public bool CheckSources { get; set; } = true;
            public long Issues { get; set; }
        }
    }
}
