using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Custos.Core;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    // Trial writes use the saved task or the administrator's local bindings and the backup identity.
    private void PreparePathCheck(SourceVolumeWork work, TaskPathCheck check, PathVariables variables, DateTime now, CancellationToken token)
    {
        var task = work.Task.Clone();
        if (work.IncludePreview)
        {
            if (!check.IsTemplate && TryDatabase(db => db.GetBackupState(task.Id)) is { } history)
            {
                foreach (string line in BackupForecast.Describe(task, history, new DateTimeOffset(now), TimeZoneInfo.Local))
                {
                    check.PreviewLine(line);
                }
            }
            check.PreviewFilters(task.Filters);
        }
        try
        {
            BackupEngine.CheckSupported(task);
        }
        catch (BackupException ex)
        {
            check.Unavailable(task.Name, ex.Message);
            return;
        }

        // The backup expands the same sources before opening stores. Refuse an ambiguous write
        // probe even if an unavailable variable prevents this comparison for only one source.
        foreach (var source in task.Sources)
        {
            source.Path = variables.Expand(source.Path, out string? problem);
            if (problem is not null)
            {
                check.Unavailable(task.Name, problem);
                return;
            }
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

                if (check.IsTemplate && destination.ProtectsFiles)
                {
                    // This includes WORM with a delayed lock. A trial must not rely
                    // on being able to clean up in time.
                    check.Unavailable(label, destination.Kind == DestinationKinds.S3 ? Messages.StoreLockOn
                        : Messages.Format(Messages.StoreWormInfo, destination.WormDays, destination.WormLockHours));
                    continue;
                }

                var inspected = InspectDestination(task, destination, work, check.IsTemplate, token);
                string displayRoot = PreviewDestinationLabel(destination, inspected?.Root);
                if (work.IncludePreview)
                {
                    check.PreviewDestination(displayRoot, inspected?.Profile.VolumeIdentity);
                }
                if (inspected is null && check.IsTemplate)
                {
                    // The remote store accepted, returned and removed the trial.
                    // Its server-specific name limits cannot be measured locally.
                    check.PreviewLine(Messages.PathCheckOtherStore);
                }
                else if (inspected is null)
                {
                    check.Unavailable(label, Messages.PathCheckOtherStore, failed: false);
                }
                else
                {
                    check.AddDestination(label, inspected, displayRoot, setName, now);
                }
            }
            catch (Exception ex) when (ex is BackupException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or Custos.Core.Agent.ConfigException or System.ComponentModel.Win32Exception)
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

        var dbFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in task.DbServers)
        {
            token.ThrowIfCancellationRequested();
            string folder = DbDumpPlan.ReserveFolder(server.Engine, dbFolders);
            // An address can include a database path. Only the local preview may contain names.
            string label = $"{DbEngines.Title(server.Engine)} · {DbTools.SetFolder}/{folder}";
            if (!work.Manual)
            {
                check.Unavailable(label, Messages.PathCheckDatabase, failed: false);
                continue;
            }

            bool preview = work.IncludePreview;
            if (preview)
            {
                check.PreviewLine(label);
            }
            DbServerInfo? inventory;
            try
            {
                var request = new DbTestRequest { Server = server, TaskName = task.Name, ProfileSid = task.ProfileSid };
                if (!TestDatabase(request, variables, token, out inventory).Ok)
                {
                    inventory = null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                inventory = null;
            }
            if (inventory is null)
            {
                // Raw connection errors and tool diagnostics can contain credentials and database names.
                if (preview)
                {
                    check.PreviewLine(Messages.DbPreviewUnavailable);
                }
                check.Unavailable(label, Messages.DbPreviewUnavailable);
                continue;
            }

            var plan = new DbDumpPlan(task, server, inventory, folder);
            bool unsupported = DbEngines.IsSqlDump(server.Engine) && plan.Selected.Any(d => d.Name.StartsWith('-'));
            if (preview)
            {
                check.PreviewDatabases(plan.Selected.Count, plan.Missing.Count);
                if (server.AllDatabases)
                {
                    foreach (string name in server.Exclude)
                    {
                        token.ThrowIfCancellationRequested();
                        check.PreviewLine(Messages.Format(Messages.DbPreviewExcluded, name));
                    }
                }
                foreach (string name in plan.Missing)
                {
                    token.ThrowIfCancellationRequested();
                    check.PreviewLine(Messages.Format(Messages.DbPreviewMissing, name));
                }
                foreach (var (name, file) in plan.Selected)
                {
                    token.ThrowIfCancellationRequested();
                    check.RecordSelection("database", name, file);
                    check.PreviewLine(unsupported && name.StartsWith('-')
                        ? Messages.Format(Messages.DbNameUnsupported, name)
                        : Messages.Format(Messages.DbPreviewFile, name, file));
                }
                if (plan.UsersFile is { } users)
                {
                    check.RecordSelection("roles", server.Engine, users);
                    check.PreviewLine(Messages.Format(Messages.DbPreviewUsers, users));
                }
                if (plan.Selected.Count == 0)
                {
                    check.PreviewLine(Messages.DbNoVisible);
                }
                else if (DbEngines.IsBinary(server.Engine))
                {
                    string stage = server.Engine is DbEngines.SqlServer or DbEngines.Oracle
                        ? server.BackupDirectory! : Path.GetTempPath();
                    check.PreviewLine(Messages.Format(task.Archive.Format == ArchiveFormats.SevenZip
                        ? Messages.DbPreviewStageAll : Messages.DbPreviewStage, stage));
                }
                else
                {
                    check.PreviewLine(Messages.DbPreviewStream);
                }
            }

            bool failed = plan.Missing.Count != 0 || unsupported ||
                plan.Selected.Count == 0 && (check.IsTemplate || DbEngines.IsBinary(server.Engine));
            if (check.IsTemplate && !failed)
            {
                // A visible selection can be reviewed. Export rights and dump sizes still
                // require a real backup, but this warning alone must not block a draft.
                check.PreviewLine(Messages.DbPreviewLimits);
            }
            else
            {
                check.Unavailable(label, failed ? Messages.DbPreviewIncomplete : Messages.DbPreviewLimits, failed);
            }
        }
    }

    // On Unix the private SMB mount disappears when inspection ends. Keep the expanded share path in both previews.
    internal static string PreviewDestinationLabel(TaskDestination destination, string? inspectedRoot) =>
        destination.Kind == DestinationKinds.Unc ? destination.Path : inspectedRoot ?? DestinationStores.Label(destination);

    internal static string PreviewChildPath(string root, string name) =>
        !OperatingSystem.IsWindows() && BackupEngine.IsNetworkPath(root)
            ? root.TrimEnd('/', '\\') + (root.StartsWith('\\') ? "\\" : "/") + name
            : Path.Combine(root, name);

    private sealed record InspectedDestination(string Root, bool MayStage, DestinationPathProfile Profile, IReadOnlySet<string> TakenNames);

    // A native SMB call may keep waiting inside Windows even after cancellation. Let the volume scan carry on
    // after a bounded wait, and cap the number of such workers so importing many tasks cannot exhaust threads.
    private static readonly SemaphoreSlim PathProbeSlots = new(2);
    private static readonly TimeSpan DestinationTimeout = TimeSpan.FromSeconds(30);

    private InspectedDestination? InspectDestination(TaskDefinition task, TaskDestination destination, SourceVolumeWork work,
        bool template, CancellationToken token)
    {
        if (!work.Manual && !DestinationKinds.IsFileSystem(destination.Kind))
        {
            return null;
        }

        if (!PathProbeSlots.Wait(0, token))
        {
            throw new IOException(Messages.PathCheckStorageBusy);
        }

        var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var probe = Task.Run(() =>
        {
            using var store = Platform.OpenStore(destination);
            store.Cancellation = cancel.Token;
            if (template && destination.Kind == DestinationKinds.Usb
                && (store is not LocalStore || !PathNames.Comparer.Equals(work.TemplateUsbRoots?.GetValueOrDefault(destination.Id), store.Root)))
            {
                // The device or its mount changed after validating the resolved roots.
                throw new BackupException(Messages.TemplateBindingsInvalid);
            }
            BackupEngine.CheckDestinationRoot(Platform, task, destination, store, preview: true);
            store.CheckReady();
            if (template && destination.Kind == DestinationKinds.S3 && store is not S3Store { HasObjectLock: false })
            {
                throw new StoreException(store is S3Store { HasObjectLock: true } ? Messages.StoreLockOn : Messages.StoreLockUnknown);
            }
            if (template && store.ProtectsFiles)
            {
                throw new StoreException(Messages.PathProbeUnknown);
            }
            if (store is not LocalStore local)
            {
                if (template)
                {
                    ProbeTemplateRemote(store);
                }
                else if (work.Manual && !destination.ProtectsFiles)
                {
                    store.Probe();
                }

                return null;
            }

            if (template && destination.Kind is DestinationKinds.Unc or DestinationKinds.Usb)
            {
                local.Session.Run(() => CheckTemplateFolder(local.Root, mayCreate: true));
            }
            var profile = local.GetPathLimits(probe: work.Probe, refresh: work.Manual, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            var needsSetName = work.Task.BackupType != BackupTypes.Mirror && (work.Task.Layout.SeparateFolders || work.Task.Archive.Format != ArchiveFormats.None);
            IReadOnlySet<string> taken = needsSetName ? SetNaming.TakenNames(local, local.Root) : new HashSet<string>();
            // The final run also asks whether it may rename a set. Avoid an extra pair of writes for each
            // imported task that uses the same cached destination. The staged path covers both lengths.
            bool mayStage = local.Worm is null;
            return new InspectedDestination(local.Root, mayStage, profile, taken);
        });

        try
        {
            return probe.WaitAsync(DestinationTimeout, token).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            cancel.Cancel();
            throw new IOException(Messages.PathCheckStorageTimeout);
        }
        finally
        {
            _ = probe.ContinueWith(done =>
            {
                _ = done.Exception;
                cancel.Dispose();
                PathProbeSlots.Release();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>One metadata walk feeds all targets. Only the first details are held in memory or sent in live events.</summary>
    private sealed partial class TaskPathCheck : IDisposable
    {
        private const int JournalExamples = 12;
        private readonly TaskDefinition _task;
        private readonly List<TargetCheck> _targets = [];
        private readonly TargetCheck? _logicalNames;
        private readonly bool _remoteStore;
        private readonly bool _ftp;
        private readonly List<(string Level, string Text)> _examples = [];
        private readonly PathCheckInfo _result = new();
        private readonly string? _finalPath;
        private readonly string? _temporaryPath;
        private StreamWriter? _writer;
        private bool _missingReport;
        private bool _ownsTemporary;

        public TaskPathCheck(TaskDefinition task, bool includePreview, bool template = false)
        {
            _task = task;
            // All destinations receive the same members. Index the logical names just once, including
            // when only a remote store (without a local path profile) was selected.
            _remoteStore = task.Destinations.Any(d => !DestinationKinds.IsFileSystem(d.Kind));
            _ftp = task.Destinations.Any(d => d.Kind is DestinationKinds.Ftp or DestinationKinds.Ftps);
            if (task.Sources.Count > 1)
            {
                _logicalNames = new TargetCheck(task.Name, string.Empty, new FilePathLimits())
                {
                    Names = new PathCollisionIndex(PathNames.Comparer, mergeEquivalentDirectories: true),
                };
            }
            _selection = includePreview ? new StringBuilder() : null;
            if (template)
            {
                _templateDigest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                return;
            }

            // Do not use any caller-supplied path segments. Retain at most the latest complete report per task.
            _finalPath = ReportFile(task.Id);
            _temporaryPath = _finalPath + ".tmp";
            try
            {
                // Checks are serialized. Recover the previous unfinished report after a service crash.
                File.Delete(_temporaryPath);
                var stream = new FileStream(_temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                _ownsTemporary = true;
                _writer = new StreamWriter(stream, new UTF8Encoding(true));
                _writer.WriteLine($"{ReportLine(task.Name)} · {DateTimeOffset.Now:g}");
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
                string path = ReportFile(taskId);
                File.Delete(path);
                File.Delete(path + ".tmp");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void AddDestination(string label, InspectedDestination store, string displayRoot, string setName, DateTime now)
        {
            var profile = store.Profile;
            bool mirror = _task.BackupType == BackupTypes.Mirror;
            // Measure the actual write paths, but report generated names below the same root as the preview.
            var target = new TargetCheck(label, store.Root, profile.Limits) { DisplayRoot = displayRoot };
            _targets.Add(target);
            // Some servers never advertise their full path limit, even when the
            // write and name probes succeeded. Surface that limitation separately.
            _result.Incomplete |= !profile.WriteTested || !IsTemplate && profile.HasUnconfirmedLimits;
            string? cleanupWarning = profile.CleanupWarning;
            _result.CheckFailed |= profile.NameProbeInterrupted || cleanupWarning is not null;
            target.Details = string.Join(" ", profile.Details.Where(detail => detail != cleanupWarning));
            if (IsTemplate && (!profile.WriteTested || profile.HasUnconfirmedLimits || profile.NameProbeInterrupted))
            {
                PreviewLine(target.Details.Length == 0 ? Messages.PathProbeUnknown : target.Details);
            }
            if (cleanupWarning is not null)
            {
                if (IsTemplate)
                {
                    PreviewLine(cleanupWarning);
                }
                Detail($"{label} · {cleanupWarning}");
            }
            if (_task.Archive.Format != ArchiveFormats.None)
            {
                string ext = _task.Archive.Format == ArchiveFormats.SevenZip ? ".7z" : ".zip";
                string volume = _task.Archive.Format == ArchiveFormats.SevenZip && _task.Archive.SplitMb > 0 ? ".001" : string.Empty;
                string archive = SetNaming.MakeUnique(store.TakenNames, setName) + ext + volume;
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
                    folder = FilePathMap.UniqueSetName(profile.Limits, store.Root, setName, _task.Layout.ShortenIncompatiblePaths, store.TakenNames);
                }
                catch (IOException ex)
                {
                    string reason = store.Root == displayRoot ? ex.Message : ex.Message.Replace(store.Root, displayRoot, StringComparison.Ordinal);
                    Issue(target, PreviewChildPath(displayRoot, setName), reason, null);
                    target.CheckSources = false;
                    return;
                }
                // The writer omits staging when its extra suffix would hit a limit.
                string stage = folder + SetCatalog.PartialSuffix;
                string selected = store.MayStage && FilePathMap.StageUnderPartialName(profile.Limits, store.Root, folder) ? stage : folder;
                CheckServiceName(target, selected);
                target.Root = Path.Combine(store.Root, selected);
                target.DisplayRoot = PreviewChildPath(displayRoot, selected);
            }

            if ((_task.Sources.Count > 1 && !_task.Layout.KeepTopDir)
                || (FilePathMap.IsUnix && (profile.Limits.CaseSensitive != true || profile.Limits.NormalizationSensitive != true)))
            {
                target.Names = new PathCollisionIndex(FilePathMap.DestinationNames(profile.Limits), mergeEquivalentDirectories: !FilePathMap.IsUnix);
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
                Issue(target, PreviewChildPath(target.DisplayRoot, relative), problem, null);
            }
        }

        public void Check(string original, string logical, bool directory, long size = 0)
        {
            RecordSelection(directory ? "directory" : "file", original, logical, size);
            bool archive = _task.Archive.Format != ArchiveFormats.None;
            string? problem = FilePathMap.StorageNameProblem(logical, archive, _task.BackupType == BackupTypes.Mirror, _remoteStore, _ftp);
            if (archive || _targets.Count == 0 || problem is not null)
            {
                if (problem is null && _logicalNames is not null && CheckSpelling(_logicalNames, logical, original, directory) is { } clash)
                {
                    problem = Messages.Format(Messages.PathCheckClash, clash.Existing.Original);
                }
                if (problem is not null)
                {
                    ++_result.Issues;
                    ++_result.UnresolvedIssues;
                    foreach (var target in _targets)
                    {
                        ++target.Issues;
                    }

                    string line = ReportLine($"{original} · {problem}");
                    PreviewLine(line);
                    Detail(line);
                }

                return;
            }

            foreach (var target in _targets)
            {
                if (!target.CheckSources)
                {
                    continue;
                }

                var collision = CheckSpelling(target, logical, original, directory);
                if (collision is { } clash)
                {
                    bool canDistinguish = _task.BackupType != BackupTypes.Mirror
                        && !PathNames.Comparer.Equals(clash.Existing.Logical, clash.Requested);
                    Issue(target, original, Messages.Format(Messages.PathCheckClash, clash.Existing.Original), null, canDistinguish);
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

        private (PathCollisionIndex.Entry Existing, string Requested)? CheckSpelling(TargetCheck target, string logical, string original, bool directory)
        {
            if (target.Names is not { } index)
            {
                return null;
            }

            try
            {
                string parent = Path.GetDirectoryName(logical) ?? string.Empty;
                string originalParent = Path.GetDirectoryName(original) ?? string.Empty;
                if (target.PreviousParent != parent || target.PreviousOriginalParent != originalParent)
                {
                    target.PreviousParent = parent;
                    target.PreviousOriginalParent = originalParent;
                    target.ParentCollision = null;
                    // Folders may have been omitted by "delete empty directories". Every copied file still creates
                    // its ancestors, and e.g. "North" and "north" may coincide even when their children differ.
                    while (parent.Length > 0)
                    {
                        if (target.ParentCollision is null && index.Check(parent, originalParent, directory: true) is { } previous)
                        {
                            target.ParentCollision = (previous, parent);
                        }
                        parent = Path.GetDirectoryName(parent) ?? string.Empty;
                        originalParent = Path.GetDirectoryName(originalParent) ?? string.Empty;
                    }
                }

                return index.Check(logical, original, directory) is { } previousEntry ? (previousEntry, logical) : target.ParentCollision;
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            {
                target.Names = null;
                index.Dispose();
                Unavailable(target.Label, ex.Message);
                return null;
            }
        }

        private void Issue(TargetCheck target, string path, string reason, string? proposed, bool distinguishNames = false)
        {
            ++target.Issues;
            ++_result.Issues;
            if (proposed is null && !distinguishNames)
            {
                ++_result.UnresolvedIssues;
            }

            string line = Messages.Format(Messages.PathCheckIssue, path, target.Label, reason);
            if (!string.IsNullOrEmpty(proposed))
            {
                line += " " + Messages.Format(Messages.PathCheckPreview, proposed);
            }

            bool canAdapt = _task.Layout.ShortenIncompatiblePaths && (proposed is not null || distinguishNames);
            PreviewLine(ReportLine(line));
            Detail(line, canAdapt ? LogLineLevels.Info : LogLineLevels.Warning);
        }

        public void Unavailable(string label, string reason, bool failed = true)
        {
            _result.Incomplete = true;
            _result.CheckFailed |= failed;
            string line = ReportLine($"{label} · {reason}");
            PreviewLine(line);
            if (_result.Destinations.Count < JournalExamples)
            {
                _result.Destinations.Add(line);
            }

            Detail(line, failed ? LogLineLevels.Warning : LogLineLevels.Info);
        }

        private void Detail(string line, string level = LogLineLevels.Warning)
        {
            line = ReportLine(line);
            if (_examples.Count < JournalExamples)
            {
                _examples.Add((level, line));
            }

            Write(line);
        }

        // POSIX filenames may contain newlines or terminal control characters. Keep one item per report line.
        private static string ReportLine(string text)
        {
            static bool NeedsEscape(char value) => char.GetUnicodeCategory(value) is UnicodeCategory.Control
                or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
            if (!text.Any(NeedsEscape))
            {
                return text;
            }

            var result = new StringBuilder(text.Length);
            foreach (char character in text)
            {
                if (NeedsEscape(character))
                {
                    result.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                }
                else
                {
                    result.Append(character);
                }
            }

            return result.ToString();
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
            if (_temporaryPath is null || _finalPath is null)
            {
                return _result;
            }

            _result.CheckedAt = DateTimeOffset.Now;
            foreach (var target in _targets)
            {
                string line = Messages.Format(Messages.PathCheckTarget, target.Label, target.Issues);
                if (target.Details.Length > 0)
                {
                    line += " " + target.Details;
                }

                line = ReportLine(line);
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
                _result.CheckFailed = true;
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
                bool warning = _result.CheckFailed || _result.UnresolvedIssues > 0
                    || (_result.Issues > 0 && !_task.Layout.ShortenIncompatiblePaths);
                log(warning ? LogLineLevels.Warning : LogLineLevels.Info, summary);
            }

            return _result;
        }

        public void Dispose()
        {
            _templateDigest?.Dispose();
            _logicalNames?.Names?.Dispose();
            foreach (var target in _targets)
            {
                target.Names?.Dispose();
            }
            try
            {
                _writer?.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            if (_ownsTemporary && _temporaryPath is not null)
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
            public PathCollisionIndex? Names { get; set; }
            public string? PreviousParent { get; set; }
            public string? PreviousOriginalParent { get; set; }
            public (PathCollisionIndex.Entry Existing, string Requested)? ParentCollision { get; set; }
            public string Label { get; } = label;
            public string Root { get; set; } = root;
            public string DisplayRoot { get; set; } = root;
            public FilePathLimits Limits { get; } = limits;
            public string Details { get; set; } = string.Empty;
            public string? Bin { get; set; }
            public bool CheckSources { get; set; } = true;
            public long Issues { get; set; }
        }
    }
}
