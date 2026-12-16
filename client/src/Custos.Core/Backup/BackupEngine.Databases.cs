using System.Globalization;
using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Databases;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Text;

namespace Custos.Core.Backup;

/// <summary>
/// Database exports for every selected database or schema (section 6.2).
/// </summary>
/// <remarks>
/// At the start of the run every server is asked for its databases; one that cannot be reached is an error, and the
/// rest of the run goes on. Each database is then dumped whole, in every run, straight from the output of the dump
/// program into the set. Text providers also produce <c>_users.sql</c> and require an SQL end marker.
/// Binary providers finish a native export before handing it to the writer. A run with a failed dump is an error: its set is kept, but nothing is committed or deleted, so the
/// next run takes the changes again.
/// </remarks>
public sealed partial class BackupEngine
{
    private static bool HasDatabases(TaskDefinition task) => task.DbServers.Count > 0;

    // A mirror or an in-place task must never replace a live database with its own backup.
    private void CheckLocalDatabasePaths(TaskDefinition task, string root)
    {
        foreach (var server in task.DbServers)
        {
            string? path = server.Engine switch
            {
                DbEngines.Sqlite => server.DatabasePath,
                DbEngines.SqlServer or DbEngines.Oracle => server.BackupDirectory,
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || IsNetworkPath(path))
            {
                continue;
            }

            string folder = CanonicalLocalPath(root);
            string database = CanonicalLocalPath(path);
            if (IsSameOrBelow(database, folder))
            {
                throw new BackupException(Messages.Format(Messages.DestinationContainsSource, root, path));
            }
        }
    }

    /// <summary>Asks every database server of the task which databases it has and plans their dumps.</summary>
    private void PlanDatabases(RunContext run)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in run.Task.DbServers)
        {
            run.Cancellation.ThrowIfCancellationRequested();
            string folder = server.Engine;
            for (int i = 2; !folders.Add(folder); i++)
            {
                // Two servers of one engine (for example MySQL 5.7 and 8.0 of OSPanel) get folders of their own.
                folder = server.Engine + "-" + i.ToString(CultureInfo.InvariantCulture);
            }

            string where = DbServerLabel(server);
            try
            {
                if (DbProviderSettings.Problem(server) is { } problem)
                {
                    throw new BackupException(problem);
                }

                var account = server.CredentialId is { } id ? _platform.GetDbAccount(id) : null;
                var client = _platform.CreateDbClient(server, account);
                var info = client.Inspect(run.Cancellation);
                var names = SelectDatabases(run, server, info, where);
                if (names.Count == 0 && DbEngines.IsBinary(server.Engine) && (server.AllDatabases || server.Include.Count == 0))
                {
                    throw new DbException(Messages.DbNoVisible);
                }
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DbTools.UsersFileStem };
                foreach (string name in names)
                {
                    string stem = server.Engine == DbEngines.Sqlite && Path.GetExtension(name).ToLowerInvariant() is ".db" or ".sqlite" or ".sqlite3"
                        ? Path.GetFileNameWithoutExtension(name) : name;
                    string path = $"{DbTools.SetFolder}/{folder}/{DbTools.FileName(stem, used)}{DbTools.Extension(server.Engine)}";
                    run.Dumps.Add(new PlannedDump(server, client, info.Version, name, path, where));
                }

                // A workspace grant covers only the named databases, never global roles or password hashes.
                if (DbEngines.IsSqlDump(server.Engine) && server.WorkspaceInstanceId is null && run.Task.WorkspaceDatabaseId is null)
                {
                    run.Dumps.Add(new PlannedDump(server, client, info.Version, null, $"{DbTools.SetFolder}/{folder}/{DbTools.UsersFileStem}.sql", where));
                }
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.DbServerReady, where, info.Version, names.Count,
                    names.Count == 0 ? Messages.DbNoDatabases : string.Join(", ", names)));
                if (info.DataDir is { } dataDir && run.Task.Sources.Any(s => IsInside(dataDir, s.Path) || IsInside(s.Path, dataDir)))
                {
                    _log.Write(RunLogLevel.Info, Messages.Format(Messages.DbDataDirInSources, dataDir));
                }
            }
            catch (Exception ex) when (ex is DbException or BackupException)
            {
                DbFailed(run, Messages.Format(Messages.DbServerUnavailable, where, ex.Message));
                if (DbEngines.IsSingleDatabase(server.Engine) && server.DatabasePath is { Length: > 0 } path)
                {
                    string name = path.Replace('\\', '/').Split('/')[^1];
                    if (name.Length is > 0 and <= 255)
                    {
                        run.Dumps.Add(new PlannedDump(server, null, string.Empty, name, null, where) { Ok = false, Error = ex.Message });
                    }
                }
                else if (!server.AllDatabases)
                {
                    foreach (string name in server.Include)
                    {
                        run.Dumps.Add(new PlannedDump(server, null, string.Empty, name, null, where) { Ok = false, Error = ex.Message });
                    }
                }
            }
        }
    }

    /// <summary>The databases to dump: all but the system ones and the exceptions, or only the listed ones.</summary>
    private List<string> SelectDatabases(RunContext run, TaskDatabaseServer server, DbServerInfo info, string where)
    {
        var comparer = DbTools.NameComparer(server.Engine, info.CaseSensitiveNames);
        var system = DbTools.SystemDatabases(server.Engine);
        var present = info.Databases.ToHashSet(comparer);
        if (server.AllDatabases)
        {
            var excluded = server.Exclude.ToHashSet(comparer);
            return [.. info.Databases.Where(n => !system.Contains(n, comparer) && !excluded.Contains(n)).Distinct(comparer)];
        }

        var chosen = new List<string>();
        foreach (string name in server.Include.Distinct(comparer))
        {
            if (present.Contains(name) && !(DbEngines.IsBinary(server.Engine) && system.Contains(name, comparer)))
            {
                chosen.Add(info.Databases.First(n => comparer.Equals(n, name)));
                continue;
            }

            string message = Messages.Format(Messages.DbNotFound, name, where);
            DbFailed(run, message);
            run.Dumps.Add(new PlannedDump(server, null, info.Version, name, null, where) { Ok = false, Error = message });
        }

        return chosen;
    }

    /// <summary>The dumps still to take (not failed while planning).</summary>
    private static IEnumerable<PlannedDump> DumpsToTake(RunContext run) => run.Dumps.Where(d => d.File is not null && d.Ok != false);

    /// <summary>Plain sets: every dump into <c>db\…</c> of each destination, before the files.</summary>
    private void WriteDumps(RunContext run)
    {
        var buffer = new byte[BufferSize];
        foreach (var dump in DumpsToTake(run).ToList())
        {
            run.Pause.WaitWhilePaused(run.Cancellation);
            run.Cancellation.ThrowIfCancellationRequested();
            if (run.ActiveTargets.Count == 0)
            {
                break;
            }

            string relative = LocalSetPath(dump.File!);
            using var reader = OpenDump(run, dump);
            if (reader is null)
            {
                continue;
            }

            var outputs = new List<Output>();
            try
            {
                foreach (var target in run.ActiveTargets)
                {
                    var store = target.Store;
                    string final = store.Combine(target.WriteFolder, relative);
                    try
                    {
                        if (store.Parent(final) is { } folder)
                        {
                            CreateFolder(target, folder);
                        }

                        outputs.Add(new Output(target, store.BeginWrite(final, TempSuffix, StoreWriteMode.Stream), final));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        FailTarget(run, target, Messages.Format(Messages.DestinationWriteFailed, target.Label, ex.Message));
                    }
                }

                int read;
                while (outputs.Count > 0 && (read = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    WriteOutputs(run, outputs, buffer, read);
                }

                if (outputs.Count == 0)
                {
                    // Every destination failed and says why.
                    break;
                }

                // A failed dump is not kept: the file is removed, the manifest says why.
                DumpDone(run, dump, reader, stored: reader.Error is null);
                if (dump.Ok != true)
                {
                    AbandonOutputs(outputs);
                    continue;
                }

                for (int i = outputs.Count - 1; i >= 0; i--)
                {
                    var output = outputs[i];
                    try
                    {
                        output.Writer.Commit();
                        output.Target.Files++;
                        output.Target.Bytes += dump.Bytes;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        outputs.RemoveAt(i);
                        Abandon(output);
                        FailTarget(run, output.Target, Messages.Format(Messages.DestinationWriteFailed, output.Target.Label, ex.Message));
                    }
                }

                outputs.Clear();
            }
            finally
            {
                AbandonOutputs(outputs);
            }
        }

        lock (_sync)
        {
            _progress.CurrentFile = null;
        }

        Report(force: true);
    }

    // 7z sorts the manifest before db/. Unlike SQL, a binary dump has no end marker.
    // Finish and hash these exports first, keep the same handles and verify the bytes again as 7z reads them.
    private void PrepareBinaryArchiveDumps(RunContext run)
    {
        foreach (var dump in DumpsToTake(run).Where(d => DbEngines.IsBinary(d.Server.Engine)))
        {
            run.Pause.WaitWhilePaused(run.Cancellation);
            run.Cancellation.ThrowIfCancellationRequested();
            try
            {
                _progress.CurrentFile = ArchivePaths.ToWindows(dump.File!);
                Report(force: true);
                var staged = dump.Client!.StartDump(dump.Database, dump.Version, run.Cancellation);
                dump.Staged = staged;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[BufferSize];
                int read;
                while ((read = staged.Output.Read(buffer)) > 0)
                {
                    run.Pause.WaitWhilePaused(run.Cancellation);
                    run.Cancellation.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                }
                if (staged.Output.Position == 0 || staged.WaitForExit().Code != 0)
                {
                    throw new DbException(Messages.DbOutputInvalid);
                }
                dump.Bytes = staged.Output.Position;
                dump.Sha256 = SetManifest.ToHex(hash.GetHashAndReset());
                staged.Output.Position = 0;
            }
            catch (DbException ex)
            {
                Record(run, dump, ok: false, 0, null, ex.Message);
            }
        }
    }

    /// <summary>Archives: one item per dump, opened when the writer gets to it. The dumps come first in ZIP; 7-Zip
    /// packs them after the manifest (sorted by name), which then lists them without a result.</summary>
    private List<ArchiveItem> DumpItems(RunContext run) =>
    [
        .. DumpsToTake(run).Select(dump => new ArchiveItem
        {
            Path = dump.File!,
            ModifiedUtc = run.Request.StartedAt.UtcDateTime,
            Open = () => OpenDumpForArchive(run, dump),
        }),
    ];

    private DumpStream? OpenDumpForArchive(RunContext run, PlannedDump dump)
    {
        var reader = OpenDump(run, dump);
        if (reader is null)
        {
            return null;
        }

        try
        {
            if (reader.Prefetch())
            {
                reader.Completed += (_, _) => DumpDone(run, dump, reader, stored: true);
                return reader;
            }

            DumpDone(run, dump, reader, stored: false);
            reader.Dispose();
            return null;
        }
        catch
        {
            // No writer owns this stream yet. Also release a pre-staged 7z export on cancellation.
            reader.Dispose();
            throw;
        }
    }

    /// <summary>Starts a dump program. Null if it could not be started (the reason is recorded).</summary>
    private DumpStream? OpenDump(RunContext run, PlannedDump dump)
    {
        run.Pause.WaitWhilePaused(run.Cancellation);
        run.Cancellation.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _progress.CurrentFile = run.Remote?.Exports?.Sqlite == true
                ? SqliteLabel(run, dump) + ".sqlite" : ArchivePaths.ToWindows(dump.File!);
        }

        // An SSH snapshot is one indivisible set. Do not start another export after a failed
        // dump, even when its transport receipt was valid but the SQL end marker was missing.
        if (run.Request.Snapshot is not null && run.DbErrors != 0)
        {
            throw new BackupException(SnapshotDumpError(run));
        }
        Report(force: true);
        run.Request.SnapshotGuard?.Invoke();
        if (run.Remote?.Exports?.Sqlite == true && dump == run.Dumps[0])
        {
            _log.Write(RunLogLevel.Info, Messages.SnapshotStarted);
        }
        try
        {
            var started = dump.Staged ?? dump.Client!.StartDump(dump.Database, dump.Version, run.Cancellation);
            dump.Staged = null;
            return new DumpStream(started, dump.Server.Engine,
                () =>
                {
                    run.Pause.WaitWhilePaused(run.Cancellation);
                    run.Cancellation.ThrowIfCancellationRequested();
                },
                DumpRead);
        }
        catch (DbException ex)
        {
            Record(run, dump, ok: false, 0, null, ex.Message);
            return null;
        }
    }

    private void DumpRead(int count)
    {
        lock (_sync)
        {
            _progress.BytesDone += count;
            _speed.Add(count);
        }

        Report(force: false);
    }

    /// <summary>Records how a dump that was read to its end (or failed at its start) went.</summary>
    /// <param name="stored">Its data stays in the set.</param>
    private void DumpDone(RunContext run, PlannedDump dump, DumpStream reader, bool stored)
    {
        run.Cancellation.ThrowIfCancellationRequested();
        if (DbEngines.IsBinary(dump.Server.Engine) && run.Access is not null &&
            (reader.Error is not null || dump.Sha256 is not null && (dump.Sha256 != reader.Sha256 || dump.Bytes != reader.Bytes)))
        {
            throw new BackupException(run.Request.Snapshot is null ? Messages.DbOutputInvalid : SnapshotDumpError(run));
        }
        Record(run, dump, reader.Error is null, reader.Bytes, stored ? reader.Sha256 : null, reader.Error);
    }

    /// <param name="sha256">SHA-256 of what lies in the set; null when nothing does.</param>
    private void Record(RunContext run, PlannedDump dump, bool ok, long bytes, string? sha256, string? error)
    {
        lock (_sync)
        {
            dump.Ok = ok;
            dump.Bytes = bytes;
            dump.Sha256 = sha256;
            dump.Error = error;
            dump.InSet = sha256 is not null;
            _progress.CurrentFile = null;
            if (ok)
            {
                run.Result.SourceFiles++;
                run.Result.SourceBytes += bytes;
                run.Result.FilesProcessed++;
                run.StoredBytes += bytes;
                if (run.Access is null)
                {
                    run.Result.BytesWritten += bytes;
                }

                string title = run.Remote?.Exports?.Sqlite == true ? "SQLite " + SqliteLabel(run, dump) : DumpTitle(dump);
                _log.Write(RunLogLevel.Info, Messages.Format(Messages.DumpWritten, title, Sizes.Format(bytes)));
            }
            else
            {
                DbFailed(run, run.Request.Snapshot is null
                    ? Messages.Format(Messages.DumpFailed, DumpTitle(dump), error)
                    : SnapshotDumpError(run));
            }
        }
    }

    /// <summary>A database problem: the run becomes an error, the rest goes on.</summary>
    private void DbFailed(RunContext run, string message)
    {
        lock (_sync)
        {
            run.DbErrors++;
            run.Result.Errors++;
            run.Result.ErrorMessage ??= message;
            _log.Write(RunLogLevel.Error, message);
        }
    }

    /// <summary>The dumps as the manifest lists them.</summary>
    private static List<ManifestDatabase> ManifestDatabases(RunContext run) =>
    [
        .. run.Dumps.Select(d => new ManifestDatabase
        {
            Engine = d.Server.Engine,
            Name = d.Database,
            File = d.File is not null && (d.Ok is null || d.InSet) ? d.File : null,
            Server = d.Address ?? DbAddress(d.Server),
            Bytes = d.Ok is null && d.Sha256 is null ? null : d.Bytes,
            Sha256 = d.Sha256,
            Ok = d.Ok ?? (d.Sha256 is null ? null : true),
            Error = d.Error,
        }),
    ];

    /// <summary>The databases of the run for its record and the server (A.5); dumps never taken count as failed.</summary>
    private static void FinishDatabases(RunContext run)
    {
        foreach (var dump in run.Dumps.Where(d => d.Database is not null))
        {
            run.Result.Databases.Add(new DatabaseResult
            {
                Engine = dump.Server.Engine,
                Name = run.Remote?.Exports?.Sqlite == true ? SqliteLabel(run, dump) : dump.Database!,
                Bytes = dump.Bytes,
                Ok = dump.Ok == true,
                Error = dump.Ok == true ? null : dump.Error ?? Messages.DumpNotTaken,
            });
        }
    }

    /// <summary>"MySQL 127.0.0.1:3306".</summary>
    internal static string DbServerLabel(TaskDatabaseServer server) => string.Concat(DbEngines.Title(server.Engine), " ", DbAddress(server));

    /// <summary>"127.0.0.1:3306".</summary>
    internal static string DbAddress(TaskDatabaseServer server) => DbEngines.Address(server);

    private static string SqliteLabel(RunContext run, PlannedDump dump) =>
        "#" + (run.Dumps.IndexOf(dump) + 1).ToString(CultureInfo.InvariantCulture);

    private static string DumpTitle(PlannedDump dump) => dump.Database is null
        ? Messages.Format(Messages.DumpUsersTitle, dump.Where)
        : Messages.Format(Messages.DumpDatabaseTitle, dump.Database, dump.Where);

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or lies inside it.</summary>
    private static bool IsInside(string path, string folder)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(folder))
        {
            return false;
        }

        string a = path.Replace('/', '\\').TrimEnd('\\') + "\\";
        string b = folder.Replace('/', '\\').TrimEnd('\\') + "\\";
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One dump of the run.</summary>
    private sealed class PlannedDump(TaskDatabaseServer server, IDbClient? client, string version, string? database, string? file, string where)
    {
        public TaskDatabaseServer Server { get; } = server;

        public IDbClient? Client { get; } = client;

        public IDbDump? Staged { get; set; }

        public string Version { get; } = version;

        /// <summary>Null = the users and rights of the server.</summary>
        public string? Database { get; } = database;

        /// <summary>Path in the set ("db/mysql/site_db.sql"); null when there is nothing to take.</summary>
        public string? File { get; } = file;

        /// <summary>"MySQL 127.0.0.1:3306".</summary>
        public string Where { get; } = where;

        /// <summary>The server in the manifest; null = host:port of <see cref="Server"/> (a Linux server: its address).</summary>
        public string? Address { get; init; }

        /// <summary>Null until the dump is taken.</summary>
        public bool? Ok { get; set; }

        /// <summary>Stored in the set (a failed dump in an archive is, with its failure line).</summary>
        public bool InSet { get; set; }

        public long Bytes { get; set; }

        public string? Sha256 { get; set; }

        public string? Error { get; set; }
    }
}
