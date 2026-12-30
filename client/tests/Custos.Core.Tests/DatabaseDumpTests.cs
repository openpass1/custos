using System.Security.Cryptography;
using System.Text;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

/// <summary>Dumps of databases in a backup run and their restore (section 6.2), with servers played by <see cref="FakeDbClient"/>.</summary>
public sealed class DatabaseDumpTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Modified = new(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private readonly MemoryFileStateStore _store = new();
    private readonly TestLog _log = new();
    private readonly string _source;
    private readonly string _backup;
    private readonly FakeDbClient _mysql = new(DbEngines.MySql);
    private readonly FakeDbClient _postgres = new(DbEngines.PostgreSql) { Version = "17.6" };

    public DatabaseDumpTests()
    {
        _source = _temp.Combine("Data");
        _backup = _temp.Combine("Backup");
        _temp.WriteFile("Data/a.txt", "alpha", Modified);
        _mysql.Databases.AddRange(["information_schema", "mysql", "performance_schema", "sys", "shop", "blog", "old site"]);
        _postgres.Databases.AddRange(["postgres", "crm"]);
        _platform.DbClients = (server, _) => server.Engine == DbEngines.PostgreSql ? _postgres : _mysql;
        _platform.DbAccounts["root-account"] = new DbAccount("root", "secret");
    }

    public void Dispose() => _temp.Dispose();

#if !CUSTOS_LEGACY
    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Live_sqlite_includes_committed_wal_and_restores_a_standalone_verified_database(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string source = _temp.Combine("accounting.db");
        using var db = OpenSqlite(source);
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE docs(id INTEGER); INSERT INTO docs VALUES(42);";
        command.ExecuteNonQuery();
        Assert.True(new FileInfo(source + "-wal").Length > 0);
        using var transaction = db.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO docs VALUES(43)";
        command.ExecuteNonQuery();

        _platform.DbClients = null;
        var task = NewTask(format);
        task.Sources.Clear();
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = source }];
        task.Verify = new VerifyOptions { EveryRuns = 1 };
        var result = Run(task, Start);
        Assert.True(result.Status == RunStatuses.Success, string.Join(Environment.NewLine, _log.Lines.Select(l => l.Message)));
        transaction.Commit();
        Assert.True(Assert.Single(result.Databases).Ok);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        var set = Assert.Single(sets);
        var dump = Assert.Single(set.Header.Databases);
        Assert.True(dump.Ok);
        Assert.Equal("db/sqlite/accounting.sqlite", dump.File);
        Assert.True(dump.Bytes > 0);
        Assert.NotNull(dump.Sha256);
        string target = _temp.Combine("Restored");
        var restore = Restore(sets, set, target, dumpsFolder: null);
        Assert.Equal(RunStatuses.Success, restore.Status);
        Assert.Equal(0, restore.Warnings);
        string copy = Path.Combine(target, dump.File!);
        Assert.Equal(dump.Sha256, SetManifest.ToHex(SHA256.HashData(File.ReadAllBytes(copy))));
        using var restored = OpenSqlite(copy);
        using var read = restored.CreateCommand();
        read.CommandText = "SELECT group_concat(id) FROM docs";
        Assert.Equal("42", read.ExecuteScalar());
        string guide = Read(target, "db", "README.txt");
        Assert.Contains("SQLite", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("mysql", guide, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Invalid_sqlite_never_creates_or_overwrites_a_database()
    {
        _platform.DbClients = null;
        string source = _temp.Combine("db");
        var task = NewTask(ArchiveFormats.None);
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = source }];
        var result = Run(task, Start);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.False(Assert.Single(result.Databases).Ok);
        Assert.False(File.Exists(source));
        File.WriteAllText(source, "not a database");
        Assert.Equal(RunStatuses.Error, Run(task, Start.AddMinutes(2)).Status);
        Assert.Equal("not a database", File.ReadAllText(source));
    }

    [Theory]
    [InlineData("content")]
    [InlineData("hash")]
    [InlineData("file")]
    public void Damaged_binary_backup_is_never_restored_as_a_valid_database(string damage)
    {
        _platform.DbClients = null;
        string source = _temp.Combine("live.sqlite");
        using var db = OpenSqlite(source);
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE docs(id INTEGER)";
        command.ExecuteNonQuery();
        var task = NewTask(ArchiveFormats.None);
        task.Sources.Clear();
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = source }];
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        var set = Assert.Single(sets);
        var dump = Assert.Single(set.Header.Databases);
        string file = dump.File!;
        switch (damage)
        {
            case "content":
                File.AppendAllText(Path.Combine(set.Location, file), "corruption");
                break;
            case "hash":
                dump.Sha256 = null;
                break;
            case "file":
                dump.File = null;
                dump.Ok = false;
                break;
        }
        string target = _temp.Combine("restore");
        var restored = Restore(sets, set, target, dumpsFolder: null);
        Assert.Equal(RunStatuses.Error, restored.Status);
        Assert.Equal(1, restored.FilesFailed);
        Assert.False(File.Exists(Path.Combine(target, file)));
    }

    [Fact]
    public void SQLite_target_cannot_contain_the_live_file()
    {
        _platform.DbClients = null;
        var task = NewTask(ArchiveFormats.None);
        string source = Path.Combine(_backup, "db", "sqlite", "live.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "original");
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = source }];
        var result = Run(task, Start);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains(_log.Lines, line => line.Message.Contains(Messages.Format(Messages.DestinationContainsSource, _backup, source), StringComparison.Ordinal));
        Assert.Equal("original", File.ReadAllText(source));
    }

    [Fact]
    public void Staging_interrupted_before_open_cleans_its_own_file_only()
    {
        using var stop = new CancellationTokenSource();
        string folder = _temp.Combine("staging");
        Directory.CreateDirectory(folder);
        string keep = Path.Combine(folder, "previous.bak");
        File.WriteAllText(keep, "previous");
        Assert.Throws<OperationCanceledException>(() => NativeDb.Stage(folder, ".bak", path =>
        {
            File.WriteAllText(path, "partial");
            stop.Cancel();
        }, stop.Token));
        Assert.Equal(keep, Assert.Single(Directory.GetFiles(folder)));
    }

    private static SqliteConnection OpenSqlite(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
#endif

#if !CUSTOS_LEGACY
    private TaskDefinition WorkspaceTask(string format) => new()
    {
        Name = "DB-01", WorkspaceDatabaseId = Guid.NewGuid().ToString("N"), BackupType = BackupTypes.Full,
        Destinations = [new TaskDestination { Path = _backup }],
        DbServers = [new TaskDatabaseServer
        {
            Engine = DbEngines.MySql, Host = "localhost", Port = 3306, BinDir = "/usr/bin",
            WorkspaceInstanceId = new string('b', 64), AllDatabases = false, Include = ["old site", "shop"],
        }],
        Vss = new VssOptions { Enabled = false }, Schedule = new ScheduleOptions { CatchUp = false },
        Archive = new ArchiveOptions { Format = format }, Verify = new VerifyOptions { EveryRuns = 1 },
        Retention = new RetentionOptions { Mode = RetentionModes.None },
    };

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void Workspace_database_exports_need_approval_and_never_implicitly_dump_neighbours_or_accounts(string format)
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // Workspace roots are always absolute Linux paths.
        }
        var task = WorkspaceTask(format);
        Assert.Equal(RunStatuses.Error, Run(task, Start).Status);
        Assert.Empty(_mysql.Dumped);
        int checks = 0;
        var accepted = Run(task, Start.AddMinutes(1), (_, _) => ++checks);
        Assert.Equal(RunStatuses.Success, accepted.Status);
        Assert.True(checks >= 2);
        Assert.Equal(["old site", "shop"], _mysql.Dumped);
        var original = Assert.Single(SetCatalog.Scan(_backup, task.Id, Access()));
        Assert.Equal(["old site", "shop"], original.Header.Databases.Select(db => db.Name));
        Assert.True(Assert.Single(accepted.Verify.Checks).Ok);

        _mysql.Broken.Add("shop");
        var broken = Run(task, Start.AddMinutes(2), (_, _) => { });
        Assert.Equal(RunStatuses.Error, broken.Status);
        Assert.Equal(original.Header.RunId, Assert.Single(SetCatalog.Scan(_backup, task.Id, Access())).Header.RunId);
        _mysql.Broken.Clear();

        int rechecks = 0;
        var revoked = Run(task, Start.AddMinutes(3), (_, _) =>
        {
            if (++rechecks > 1)
            {
                throw new BackupException(Messages.WorkspaceDbPermission);
            }
        });
        Assert.Equal(RunStatuses.Error, revoked.Status);
        Assert.Equal(original.Header.RunId, Assert.Single(SetCatalog.Scan(_backup, task.Id, Access())).Header.RunId);
    }

    [Fact]
    public void Workspace_database_retains_the_verified_copy_on_an_independent_healthy_target()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var task = WorkspaceTask(ArchiveFormats.Zip);
        task.Destinations.Add(new TaskDestination { Path = _temp.Combine("Data", "a.txt") });
        var result = Run(task, Start, (_, _) => { });
        Assert.NotEqual(RunStatuses.Success, result.Status);
        Assert.Contains(result.Destinations, d => d.Status == RunStatuses.Error);
        Assert.Contains(result.Destinations, d => d.Status == RunStatuses.Success);
        var set = Assert.Single(SetCatalog.Scan(_backup, task.Id, Access()));
        Assert.Equal(2, set.Header.Databases.Count);
        Assert.Equal("alpha", File.ReadAllText(task.Destinations[1].Path));
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void Stopping_a_workspace_database_run_before_publication_preserves_the_previous_point(string format)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        var task = WorkspaceTask(format);
        Assert.Equal(RunStatuses.Success, Run(task, Start, (_, _) => { }).Status);
        string previous = Assert.Single(SetCatalog.Scan(_backup, task.Id, Access())).Header.RunId;
        _mysql.Dumped.Clear();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var result = Run(task, Start.AddMinutes(1), (_, token) =>
        {
            if (_mysql.Dumped.Count == 2)
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
            }
        }, stop.Token);
        Assert.Equal(RunStatuses.Aborted, result.Status);
        Assert.Equal(previous, Assert.Single(SetCatalog.Scan(_backup, task.Id, Access())).Header.RunId);
    }
#endif

    [Fact]
    public void Dumps_go_into_db_of_a_plain_set_with_the_users_and_the_manifest_lists_them()
    {
        var task = NewTask(ArchiveFormats.None);
        task.DbServers[0].Exclude = ["blog"];

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Success, result.Status);
        string set = Path.Combine(_backup, result.SetName!);
        Assert.Equal(_mysql.Sql("shop"), Read(set, "db", "mysql", "shop.sql"));
        Assert.Equal(_mysql.Sql("old site"), Read(set, "db", "mysql", "old_site.sql"));
        Assert.Equal(_mysql.Sql("_users"), Read(set, "db", "mysql", "_users.sql"));
        Assert.False(File.Exists(Path.Combine(set, "db", "mysql", "blog.sql")));
        Assert.Equal("alpha", Read(set, "Data", "a.txt"));
        Assert.Equal(["shop", "old site", null], _mysql.Dumped);

        var header = ReadHeader(set);
        Assert.Equal(3, header.Databases.Count);
        var shop = header.Databases.Single(d => d.Name == "shop");
        Assert.Equal("db/mysql/shop.sql", shop.File);
        Assert.Equal("127.0.0.1:3306", shop.Server);
        Assert.True(shop.Ok);
        Assert.Equal(Sha256(_mysql.Sql("shop")), shop.Sha256);
        Assert.Equal(Encoding.UTF8.GetByteCount(_mysql.Sql("shop")), shop.Bytes);
        Assert.True(header.Databases.Single(d => d.IsUsers).Ok);

        Assert.Equal(2, result.Databases.Count);
        Assert.All(result.Databases, d => Assert.True(d.Ok));
        Assert.Equal(4, result.SourceFiles);
        Assert.Contains(_log.Lines, l => l.Message.Contains("shop", StringComparison.Ordinal) && l.Message.Contains("old site", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_the_chosen_databases_are_dumped_and_a_missing_one_is_an_error()
    {
        var task = NewTask(ArchiveFormats.None);
        task.DbServers[0].AllDatabases = false;
        task.DbServers[0].Include = ["SHOP", "gone"];

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(RunStatuses.Error, Assert.Single(result.Destinations).Status);
        Assert.Equal(["shop", null], _mysql.Dumped);
        var gone = result.Databases.Single(d => d.Name == "gone");
        Assert.False(gone.Ok);
        Assert.Contains("gone", gone.Error, StringComparison.Ordinal);
        string set = Path.Combine(_backup, result.SetName!);
        Assert.True(File.Exists(Path.Combine(set, "db", "mysql", "shop.sql")));
        var header = ReadHeader(set);
        Assert.Equal(RunStatuses.Error, header.Status);
        Assert.Null(header.Databases.Single(d => d.Name == "gone").File);
    }

    [Fact]
    public void A_broken_dump_is_an_error_but_the_set_is_kept_without_it()
    {
        var task = NewTask(ArchiveFormats.None);
        _mysql.Broken.Add("blog");

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        string set = Path.Combine(_backup, result.SetName!);
        Assert.True(File.Exists(Path.Combine(set, "db", "mysql", "shop.sql")));
        Assert.False(File.Exists(Path.Combine(set, "db", "mysql", "blog.sql")));
        Assert.Empty(Directory.GetFiles(Path.Combine(set, "db", "mysql"), "*.partial"));
        Assert.Equal("alpha", Read(set, "Data", "a.txt"));
        var blog = ReadHeader(set).Databases.Single(d => d.Name == "blog");
        Assert.False(blog.Ok);
        Assert.Null(blog.File);
        Assert.Contains("2", blog.Error, StringComparison.Ordinal);
        Assert.Contains(_log.Lines, l => l.Message == Messages.DbSetKeptNotCommitted);
        Assert.Contains((RunLogLevel.Info, Messages.MixedCaptureResult), _log.Lines);

        // Not committed: the next incremental run is a full one again.
        task.BackupType = BackupTypes.Incremental;
        _mysql.Broken.Clear();
        var next = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Success, next.Status);
        Assert.Equal(BackupTypes.Full, next.BackupType);
    }

    [Theory]
    [InlineData(ArchiveFormats.None, false)]
    [InlineData(ArchiveFormats.Zip, false)]
    [InlineData(ArchiveFormats.Zip, true)]
    [InlineData(ArchiveFormats.SevenZip, false)]
    [InlineData(ArchiveFormats.SevenZip, true)]
    public void Stored_verification_does_not_pass_a_set_with_a_failed_dump(string format, bool missing)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        if (format == ArchiveFormats.Zip)
        {
            _platform.ArchivesOverride = new NameSortingArchives(_platform.Archives);
        }
        var task = NewTask(format);
        if (format != ArchiveFormats.SevenZip)
        {
            (missing ? _mysql.Refused : _mysql.Broken).Add("blog");
        }
        var broken = Run(task, Start);
        if (format == ArchiveFormats.SevenZip)
        {
            // New agents refuse to publish this archive. Old sets still need safe extraction and verification.
            var original = Assert.Single(SetCatalog.Scan(_backup, task.Id, Access()));
            var files = Unpack(original);
            const string blog = @"db\mysql\blog.sql";
            if (missing)
            {
                Assert.True(files.Remove(blog));
            }
            else
            {
                files[blog] = _mysql.Sql("blog", complete: false) + DumpCheck.IncompleteMarker;
            }
            SevenZipCheck.RewriteTextArchive(_platform.Archives, original.Location, files);
            var sets = SetCatalog.Scan(_backup, task.Id, Access());
            var legacy = Assert.Single(sets);
            Assert.Equal(missing, SetCatalog.IsIncomplete(legacy.Header));
            string target = _temp.Combine("Recovered");
            var restored = Restore(sets, legacy, target, dumpsFolder: null);
            Assert.Equal(RunStatuses.Warning, restored.Status);
            Assert.True(restored.SourceIncomplete);
            Assert.False(File.Exists(Path.Combine(target, "db", "mysql", "blog.sql")));
            Assert.Equal(_mysql.Sql("shop"), Read(target, "db", "mysql", "shop.sql"));
        }
        _mysql.Broken.Clear();
        _mysql.Refused.Clear();
        task.Verify.StoredEveryDays = 1;
        var result = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains(result.Verify.Checks, item => item.SetName == broken.SetName && !item.Ok);
        Assert.Contains(result.Verify.Checks, item => item.SetName == result.SetName && item.Ok);
    }

    [Fact]
    public void A_dump_without_its_end_line_fails_even_with_exit_code_zero()
    {
        var fake = new FakeDbClient(DbEngines.MySql);
        fake.Databases.Add("shop");
        var check = DumpCheck.Problem(DbEngines.MySql, Encoding.UTF8.GetBytes(fake.Sql("shop", complete: false)), new DbDumpExit(0, string.Empty));
        Assert.Equal(Messages.DumpNoEndLine, check);
        Assert.Null(DumpCheck.Problem(DbEngines.MySql, Encoding.UTF8.GetBytes(fake.Sql("shop")), new DbDumpExit(0, string.Empty)));
        Assert.NotNull(DumpCheck.Problem(DbEngines.MySql, Encoding.UTF8.GetBytes(fake.Sql("shop")), new DbDumpExit(1, "oops")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SevenZip_rejects_a_failed_export_after_the_manifest_and_preserves_the_previous_point(bool refused, bool alreadyIncomplete)
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        var task = NewTask(ArchiveFormats.SevenZip);
        task.Retention.KeepFull = 1;
        task.Archive.Level = 0;
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string? previous = _store.GetBackupState(task.Id).LastRunId;
        if (alreadyIncomplete)
        {
            // A separate omission already recorded by the early manifest cannot excuse a late one.
            task.DbServers[0].AllDatabases = false;
            task.DbServers[0].Include = ["gone", "blog", "shop"];
        }
        (refused ? _mysql.Refused : _mysql.Broken).Add("blog");
        var failed = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Error, failed.Status);
        Assert.False(failed.Databases.Single(d => d.Name == "blog").Ok);
        Assert.Equal(RunStatuses.Error, Assert.Single(failed.Destinations).Status);
        Assert.Equal(previous, _store.GetBackupState(task.Id).LastRunId);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        var set = Assert.Single(sets);
        Assert.Equal(previous, set.Header.RunId);
        Assert.Equal(set.Location, Assert.Single(Directory.GetFiles(_backup)));
        string target = _temp.Combine("Recovered");
        Assert.Equal(RunStatuses.Success, Restore(sets, set, target, dumpsFolder: null).Status);
        Assert.Equal(_mysql.Sql("blog"), Read(target, "db", "mysql", "blog.sql"));
    }

    [Fact]
    public void An_unreachable_server_is_an_error_and_the_files_are_still_copied()
    {
        var task = NewTask(ArchiveFormats.None);
        _mysql.Unavailable = new DbException("Can't connect to MySQL server on '127.0.0.1:3306'");

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains("127.0.0.1:3306", result.ErrorMessage, StringComparison.Ordinal);
        string set = Path.Combine(_backup, result.SetName!);
        Assert.Equal("alpha", Read(set, "Data", "a.txt"));
        Assert.False(Directory.Exists(Path.Combine(set, "db")));
        Assert.Empty(_mysql.Dumped);
    }

    [Theory]
    [InlineData(ArchiveFormats.None, true)]
    [InlineData(ArchiveFormats.Zip, true)]
    [InlineData(ArchiveFormats.SevenZip, true)]
    [InlineData(ArchiveFormats.None, false)]
    [InlineData(ArchiveFormats.Zip, false)]
    [InlineData(ArchiveFormats.SevenZip, false)]
    public void A_verified_file_from_an_unreachable_server_run_is_recoverable_with_a_warning(string format, bool all)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        var task = NewTask(format);
        task.Verify.EveryRuns = 1;
        task.DbServers[0].AllDatabases = all;
        task.DbServers[0].Include = all ? [] : ["shop"];
        _mysql.Unavailable = new DbException("test server offline");

        var run = Run(task, Start);
        Assert.Equal(RunStatuses.Error, run.Status);
        Assert.Equal(RunStatuses.Error, Assert.Single(run.Destinations).Status);
        Assert.True(run.Verify.ToRecord()?.Ok); // The available bytes match.
        Assert.Equal(VerifyScopes.New, run.Verify.Scope);
        Directory.Move(_source, _temp.Combine("Offline"));
        var sets = SetCatalog.Scan(_backup, taskId: null, Access());
        var set = Assert.Single(sets);
        Assert.True(SetCatalog.IsIncomplete(set.Header));
        Assert.Equal(RunStatuses.Error, set.Header.Status);
        if (all)
        {
            Assert.Empty(set.Header.Databases);
        }
        else
        {
            var missing = Assert.Single(set.Header.Databases);
            Assert.Equal("shop", missing.Name);
            Assert.False(missing.Ok);
            Assert.Null(missing.File);
        }

        string target = _temp.Combine("Recovered");
        var restored = Restore(sets, set, target, dumpsFolder: null);
        Assert.Equal(RunStatuses.Warning, restored.Status);
        Assert.True(restored.SourceIncomplete);
        Assert.Equal(1, restored.Warnings);
        Assert.Equal(1, restored.FilesRestored);
        Assert.Equal(0, restored.FilesFailed);
        Assert.Equal("alpha", Read(target, "Data", "a.txt"));
        Assert.False(Directory.Exists(Path.Combine(target, "db")));
        string warning = all ? Messages.RestoreSetIncomplete : Messages.Format(Messages.RestoreDumpMissing, "shop", "test server offline");
        Assert.Contains(_log.Lines, line => line.Level == RunLogLevel.Warning && line.Message == warning);
    }

#if !CUSTOS_LEGACY
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_working_sqlite_dump_beside_an_unreachable_server_is_restored_with_one_warning(bool all)
    {
        var task = NewTask(ArchiveFormats.None);
        task.DbServers[0].AllDatabases = all;
        task.DbServers[0].Include = all ? [] : ["shop"];
        _mysql.Unavailable = new DbException("test server offline");
        var local = new LocalBackupPlatform();
        _platform.DbClients = (server, account) => server.Engine == DbEngines.MySql ? _mysql : local.CreateDbClient(server, account);
        string source = _temp.Combine("index.db");
        using (var db = OpenSqlite(source))
        using (var command = db.CreateCommand())
        {
            command.CommandText = "CREATE TABLE files(name TEXT, content TEXT); INSERT INTO files VALUES('a.txt', 'alpha');";
            command.ExecuteNonQuery();
        }
        task.DbServers.Add(new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = source });
        Assert.Equal(RunStatuses.Error, Run(task, Start).Status);
        Directory.Move(_source, _temp.Combine("Offline"));
        File.Move(source, _temp.Combine("Offline", "index.db"));

        var sets = SetCatalog.Scan(_backup, taskId: null, Access());
        var set = Assert.Single(sets);
        Assert.True(SetCatalog.IsIncomplete(set.Header));
        string target = _temp.Combine("Recovered");
        var result = Restore(sets, set, target, dumpsFolder: null);
        Assert.True(result.SourceIncomplete);
        Assert.Equal(RunStatuses.Warning, result.Status);
        Assert.Equal(1, result.Warnings);
        Assert.Equal(2, result.FilesRestored);
        Assert.False(Directory.Exists(Path.Combine(target, "db", "mysql")));
        using var copy = OpenSqlite(Path.Combine(target, "db", "sqlite", "index.sqlite"));
        using var read = copy.CreateCommand();
        read.CommandText = "SELECT content FROM files WHERE name='a.txt'";
        Assert.Equal("alpha", Read(target, "Data", "a.txt"));
        Assert.Equal("alpha", read.ExecuteScalar());
        string guide = Read(target, "db", "README.txt");
        Assert.Contains(Messages.RestoreSetIncomplete, guide, StringComparison.Ordinal);
        Assert.DoesNotContain("shop.sql", guide, StringComparison.OrdinalIgnoreCase);
        if (!all)
        {
            Assert.Contains(Messages.Format(Messages.ReadmeMissing, "MySQL", "shop", "test server offline"), guide, StringComparison.Ordinal);
        }
    }
#endif

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void A_healthy_set_stays_complete_even_when_the_manifest_precedes_the_dumps(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        var task = NewTask(format);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var sets = SetCatalog.Scan(_backup, taskId: null, Access());
        var set = Assert.Single(sets);
        Assert.False(SetCatalog.IsIncomplete(set.Header));
        string target = _temp.Combine("Recovered");
        var result = Restore(sets, set, target, dumpsFolder: null);
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.False(result.SourceIncomplete);
        Assert.Equal(0, result.Warnings);
        Assert.Equal(_mysql.Sql("shop"), Read(target, "db", "mysql", "shop.sql"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_database_error_with_no_final_outcome_never_yields_an_importable_dump(bool emptyPath)
    {
        var task = NewTask(ArchiveFormats.None);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var original = Assert.Single(SetCatalog.Scan(_backup, task.Id));
        var (header, files) = SetCatalog.ReadManifest(original, null);
        var dump = header.Databases.Single(d => d.Name == "shop");
        dump.Ok = null;
        dump.Error = "test failure";
        if (emptyPath)
        {
            dump.File = string.Empty;
        }
        using (var stream = File.Create(Path.Combine(original.Location, SetManifest.FileName)))
        {
            SetManifest.Write(stream, header, files);
        }
        var sets = SetCatalog.Scan(_backup, taskId: null, Access());
        var set = Assert.Single(sets);
        Assert.True(SetCatalog.IsIncomplete(set.Header));
        string target = _temp.Combine("Recovered");
        var result = Restore(sets, set, target, dumpsFolder: null);
        Assert.Equal(RunStatuses.Warning, result.Status);
        Assert.True(result.SourceIncomplete);
        Assert.Equal(1, result.Warnings);
        Assert.Equal("alpha", Read(target, "Data", "a.txt"));
        Assert.False(File.Exists(Path.Combine(target, "db", "mysql", "shop.sql")));
        Assert.Equal(!emptyPath, File.Exists(Path.Combine(target, "db", "mysql", "shop.incomplete.sql")));
    }

    [Fact]
    public void A_task_with_only_databases_needs_no_sources()
    {
        var task = NewTask(ArchiveFormats.None);
        task.Sources.Clear();
        task.BackupType = BackupTypes.Incremental;

        var first = Run(task, Start);
        var second = Run(task, Start.AddDays(1));

        Assert.Equal(RunStatuses.Success, first.Status);
        Assert.Equal(RunStatuses.Success, second.Status);
        Assert.False(second.NothingToDo);
        Assert.True(File.Exists(Path.Combine(_backup, second.SetName!, "db", "mysql", "shop.sql")));
    }

    [Fact]
    public void Two_servers_of_one_engine_get_folders_of_their_own()
    {
        var task = NewTask(ArchiveFormats.None);
        task.DbServers.Add(new TaskDatabaseServer { Engine = DbEngines.MySql, BinDir = _temp.Path, Host = "127.127.126.5", Port = 3307 });
        task.DbServers.Add(new TaskDatabaseServer { Engine = DbEngines.PostgreSql, BinDir = _temp.Path, CredentialId = "root-account" });

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Success, result.Status);
        string set = Path.Combine(_backup, result.SetName!);
        Assert.True(File.Exists(Path.Combine(set, "db", "mysql", "shop.sql")));
        Assert.True(File.Exists(Path.Combine(set, "db", "mysql-2", "shop.sql")));
        Assert.True(File.Exists(Path.Combine(set, "db", "postgresql", "crm.sql")));
        Assert.True(File.Exists(Path.Combine(set, "db", "postgresql", "postgres.sql")));
        Assert.True(File.Exists(Path.Combine(set, "db", "postgresql", "_users.sql")));
        Assert.Contains(ReadHeader(set).Databases, d => d.Server == "127.127.126.5:3307");
    }

    [Fact]
    public void An_unmapped_store_cannot_replace_user_data_with_internal_set_files()
    {
        // A store without local path mapping, like a server or object store.
        _platform.WrapStore = store => new GuardedStore(store);
        var task = NewTask(ArchiveFormats.None);
        task.Layout.KeepTopDir = false;
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string? previous = _store.GetBackupState(task.Id).LastRunId;
        foreach (string name in new[] { SetManifest.FileName, UnfinishedMarker.FileName })
        {
            var path = _temp.WriteFile("Data/" + name, "user file", Modified);
            var failed = Run(task, Start.AddDays(1));
            Assert.Equal(RunStatuses.Error, failed.Status);
            Assert.Equal(previous, Assert.Single(SetCatalog.Scan(_backup, task.Id, Access())).Header.RunId);
            Assert.Equal("user file", File.ReadAllText(path));
            File.Delete(path);
        }
    }

    [Fact]
    public void A_source_folder_named_db_moves_aside()
    {
        _temp.WriteFile("Other/db/x.txt", "x", Modified);
        var task = NewTask(ArchiveFormats.None);
        task.Sources.Add(new TaskSource { Path = _temp.Combine("Other", "db") });

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Success, result.Status);
        string set = Path.Combine(_backup, result.SetName!);
        Assert.Equal("x", Read(set, "db (2)", "x.txt"));
        Assert.True(File.Exists(Path.Combine(set, "db", "mysql", "shop.sql")));
    }

    [Fact]
    public void Dumps_in_a_zip_are_checked_and_listed_with_their_checksums()
    {
        var task = NewTask(ArchiveFormats.Zip);

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Success, result.Status);
        var set = Assert.Single(SetCatalog.Scan(_backup, task.Id, Access()));
        var files = Unpack(set);
        Assert.Equal(_mysql.Sql("shop"), files[@"db\mysql\shop.sql"]);
        Assert.Equal(_mysql.Sql("_users"), files[@"db\mysql\_users.sql"]);
        var shop = set.Header.Databases.Single(d => d.Name == "shop");
        Assert.True(shop.Ok);
        Assert.Equal(Sha256(_mysql.Sql("shop")), shop.Sha256);
    }

    [Fact]
    public void A_dump_that_breaks_inside_an_archive_ends_with_the_failure_line()
    {
        _platform.ArchivesOverride = new NameSortingArchives(_platform.Archives);
        var task = NewTask(ArchiveFormats.Zip);
        _mysql.Broken.Add("blog");
        _mysql.Refused.Add("shop");

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        var set = Assert.Single(SetCatalog.Scan(_backup, task.Id, Access()));
        var files = Unpack(set);
        string blog = files[@"db\mysql\blog.sql"];
        Assert.StartsWith(_mysql.Sql("blog", complete: false), blog, StringComparison.Ordinal);
        Assert.Contains(DumpCheck.IncompleteMarker, blog, StringComparison.Ordinal);
        Assert.False(DumpCheck.HasEndLine(DbEngines.MySql, Encoding.UTF8.GetBytes(blog)));
        Assert.False(files.ContainsKey(@"db\mysql\shop.sql"));

        // As with 7-Zip, the manifest was packed before the dumps: it lists them without a result (the run history
        // has it), and the failure line marks the broken dump inside.
        Assert.All(set.Header.Databases, d => Assert.Null(d.Ok));
        Assert.False(result.Databases.Single(d => d.Name == "blog").Ok);
        Assert.False(result.Databases.Single(d => d.Name == "shop").Ok);
        Assert.True(result.Databases.Single(d => d.Name == "old site").Ok);
    }

    [Fact]
    public void Restore_puts_the_dumps_into_db_with_a_readme()
    {
        var task = NewTask(ArchiveFormats.None);
        task.DbServers.Add(new TaskDatabaseServer { Engine = DbEngines.PostgreSql, BinDir = _temp.Path, Host = "127.127.126.7" });
        Run(task, Start);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        string target = _temp.Combine("Restored");

        var result = Restore(sets, sets[0], target, dumpsFolder: null);

        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal("alpha", Read(target, "Data", "a.txt"));
        Assert.Equal(_mysql.Sql("shop"), Read(target, "db", "mysql", "shop.sql"));
        Assert.Equal(_postgres.Sql("crm"), Read(target, "db", "postgresql", "crm.sql"));
        string readme = Read(target, "db", "README.txt");
        Assert.Contains(@"mysql -h 127.0.0.1 -P 3306 -u root -p shop < db\mysql\shop.sql", readme, StringComparison.Ordinal);
        Assert.Contains("CREATE DATABASE IF NOT EXISTS `old site`", readme, StringComparison.Ordinal);
        Assert.Contains(@"mysql -h 127.0.0.1 -P 3306 -u root -p ""old site"" < db\mysql\old_site.sql", readme, StringComparison.Ordinal);
        Assert.Contains(@"createdb -h 127.127.126.7 -p 5432 -U postgres crm", readme, StringComparison.Ordinal);
        Assert.Contains(@"psql -h 127.127.126.7 -p 5432 -U postgres -d crm -f db\postgresql\crm.sql", readme, StringComparison.Ordinal);
        Assert.Contains(@"psql -h 127.127.126.7 -p 5432 -U postgres -d postgres -f db\postgresql\_users.sql", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void Restore_to_the_original_places_needs_a_folder_for_the_dumps()
    {
        var task = NewTask(ArchiveFormats.None);
        Run(task, Start);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        File.Delete(Path.Combine(_source, "a.txt"));

        var without = Restore(sets, sets[0], target: null, dumpsFolder: null);
        Assert.Equal(RunStatuses.Warning, without.Status);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(_source, "a.txt")));
        Assert.Contains(_log.Lines, l => l.Message == Messages.RestoreDumpsNoFolder);

        string dumps = _temp.Combine("Dumps");
        var with = Restore(sets, sets[0], target: null, dumpsFolder: dumps);
        Assert.Equal(RunStatuses.Success, with.Status);
        Assert.Equal(_mysql.Sql("blog"), Read(dumps, "db", "mysql", "blog.sql"));
        Assert.True(File.Exists(Path.Combine(dumps, "db", "README.txt")));
    }

    [Theory]
    [InlineData(RestoreExisting.Skip)]
    [InlineData(RestoreExisting.OverwriteOlder)]
    [InlineData(RestoreExisting.Overwrite)]
    public void The_database_readme_respects_the_existing_file_policy(RestoreExisting existing)
    {
        var task = NewTask(ArchiveFormats.None);
        task.Sources.Clear();
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        string dumps = _temp.Combine("Dumps");
        DateTime stamp = ExistingFileTime(existing);
        string guide = _temp.WriteFile("Dumps/db/README.txt", "operator notes", stamp);

        var result = Restore(sets, Assert.Single(sets), target: null, dumpsFolder: dumps, existing: existing);

        Assert.Equal(0, result.FilesFailed);
        Assert.Equal(_mysql.Sql("shop"), Read(dumps, "db", "mysql", "shop.sql"));
        if (existing == RestoreExisting.Overwrite)
        {
            Assert.Contains(@"< db\mysql\shop.sql", File.ReadAllText(guide), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("operator notes", File.ReadAllText(guide));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(guide));
        }
    }

    [Theory]
    [InlineData(ArchiveFormats.None, RestoreExisting.Skip)]
    [InlineData(ArchiveFormats.Zip, RestoreExisting.OverwriteOlder)]
    public void The_guide_only_recommends_importing_dumps_restored_from_this_set(string format, RestoreExisting existing)
    {
        var task = NewTask(format);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        string target = _temp.Combine("Restored");
        DateTime stamp = ExistingFileTime(existing);
        // Even a valid end line cannot identify an existing dump as the selected copy.
        string blog = _temp.WriteFile("Restored/db/mysql/blog.sql", _mysql.Sql("other blog"), stamp);
        string users = _temp.WriteFile("Restored/db/mysql/_users.sql", _mysql.Sql("other accounts"), stamp);

        var result = Restore(sets, Assert.Single(sets), target, dumpsFolder: null, existing: existing);

        Assert.Equal(0, result.FilesFailed);
        Assert.Equal(2, result.FilesSkipped);
        Assert.Equal(_mysql.Sql("other blog"), File.ReadAllText(blog));
        Assert.Equal(_mysql.Sql("other accounts"), File.ReadAllText(users));
        Assert.Equal(_mysql.Sql("shop"), Read(target, "db", "mysql", "shop.sql"));
        string guide = Read(target, "db", "README.txt");
        Assert.Contains(@"< db\mysql\shop.sql", guide, StringComparison.Ordinal);
        Assert.DoesNotContain(@"< db\mysql\blog.sql", guide, StringComparison.Ordinal);
        Assert.DoesNotContain(@"< db\mysql\_users.sql", guide, StringComparison.Ordinal);
    }

    [Fact]
    public void An_incomplete_dump_is_restored_under_a_name_that_says_so()
    {
        _platform.ArchivesOverride = new NameSortingArchives(_platform.Archives);
        var task = NewTask(ArchiveFormats.Zip);
        _mysql.Broken.Add("blog");
        _mysql.Unavailable = null;
        Run(task, Start);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        string target = _temp.Combine("Restored");

        var result = Restore(sets, sets[0], target, dumpsFolder: null);

        Assert.Equal(RunStatuses.Warning, result.Status);
        Assert.True(result.SourceIncomplete);
        Assert.False(File.Exists(Path.Combine(target, "db", "mysql", "blog.sql")));
        Assert.Contains(DumpCheck.IncompleteMarker, Read(target, "db", "mysql", "blog.incomplete.sql"), StringComparison.Ordinal);
        Assert.Equal(_mysql.Sql("shop"), Read(target, "db", "mysql", "shop.sql"));
        string readme = Read(target, "db", "README.txt");
        Assert.Contains(Messages.RestoreSetIncomplete, readme, StringComparison.Ordinal);
        Assert.Contains(@"db\mysql\blog.incomplete.sql", readme, StringComparison.Ordinal);
        Assert.DoesNotContain(@"< db\mysql\blog", readme, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RestoreExisting.Skip)]
    [InlineData(RestoreExisting.OverwriteOlder)]
    [InlineData(RestoreExisting.Overwrite)]
    public void Renaming_an_incomplete_dump_respects_the_existing_file_policy(RestoreExisting existing)
    {
        _platform.ArchivesOverride = new NameSortingArchives(_platform.Archives);
        var task = NewTask(ArchiveFormats.Zip);
        _mysql.Broken.Add("blog");
        Assert.Equal(RunStatuses.Error, Run(task, Start).Status);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        string target = _temp.Combine("Restored");
        DateTime stamp = ExistingFileTime(existing);
        string partial = _temp.WriteFile("Restored/db/mysql/blog.incomplete.sql", "previous partial dump", stamp);

        var result = Restore(sets, Assert.Single(sets), target, dumpsFolder: null, existing: existing);

        Assert.Equal(RunStatuses.Warning, result.Status);
        Assert.False(File.Exists(Path.Combine(target, "db", "mysql", "blog.sql")));
        Assert.Equal(_mysql.Sql("shop"), Read(target, "db", "mysql", "shop.sql"));
        Assert.DoesNotContain(@"< db\mysql\blog", Read(target, "db", "README.txt"), StringComparison.Ordinal);
        if (existing == RestoreExisting.Overwrite)
        {
            Assert.Contains(DumpCheck.IncompleteMarker, File.ReadAllText(partial), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal("previous partial dump", File.ReadAllText(partial));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(partial));
        }
    }

    [Fact]
    public void Incomplete_dump_cannot_take_the_path_of_another_database()
    {
        _platform.ArchivesOverride = new NameSortingArchives(_platform.Archives);
        _mysql.Databases.Add("blog.incomplete");
        _mysql.Broken.Add("blog");
        var task = NewTask(ArchiveFormats.Zip);
        Assert.Equal(RunStatuses.Error, Run(task, Start).Status);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        string target = _temp.Combine("Restored");
        var result = Restore(sets, Assert.Single(sets), target, dumpsFolder: null);
        Assert.Equal(RunStatuses.Warning, result.Status);
        Assert.Equal(_mysql.Sql("blog.incomplete"), Read(target, "db", "mysql", "blog.incomplete.sql"));
        Assert.Contains(DumpCheck.IncompleteMarker, Read(target, "db", "mysql", "blog.incomplete-2.sql"), StringComparison.Ordinal);
        string guide = Read(target, "db", "README.txt");
        Assert.Contains(@"< db\mysql\blog.incomplete.sql", guide, StringComparison.Ordinal);
        Assert.DoesNotContain(@"< db\mysql\blog.incomplete-2.sql", guide, StringComparison.Ordinal);
    }

    [Fact]
    public void The_dump_folder_cannot_overwrite_an_original_file_restored_in_the_same_run()
    {
        var task = NewTask(ArchiveFormats.None);
        string original = _temp.WriteFile("Data/db/mysql/blog.sql", "original document", Modified);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        File.WriteAllText(original, "untouched");

        Assert.Throws<InvalidDataException>(() => Restore(sets, Assert.Single(sets), target: null, dumpsFolder: _source,
            existing: RestoreExisting.Overwrite));
        Assert.Equal("untouched", File.ReadAllText(original));
        Assert.False(File.Exists(Path.Combine(_source, "db", "mysql", "shop.sql")));
    }

    [Theory]
    [InlineData("Data/a.txt")]
    [InlineData("db/mysql/shop.sql")]
    public void Invalid_or_duplicate_dump_locations_are_rejected_before_writing(string file)
    {
        var task = NewTask(ArchiveFormats.None);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        var set = Assert.Single(sets);
        set.Header.Databases.Single(database => database.Name == "blog").File = file;
        string target = _temp.Combine("Restored");

        Assert.Throws<InvalidDataException>(() => Restore(sets, set, target, dumpsFolder: null));
        Assert.False(File.Exists(Path.Combine(target, "Data", "a.txt")));
    }

    [Fact]
    public void Instructions_do_not_replace_a_restored_document_in_the_dump_folder()
    {
        var task = NewTask(ArchiveFormats.None);
        string notes = _temp.WriteFile("Data/db/README.txt", "original notes", Modified);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var sets = SetCatalog.Scan(_backup, task.Id, Access());
        File.Delete(notes);
        var result = Restore(sets, Assert.Single(sets), target: null, dumpsFolder: _source);
        Assert.Equal(RunStatuses.Warning, result.Status);
        Assert.Equal("original notes", File.ReadAllText(notes));
        Assert.Equal(_mysql.Sql("blog"), Read(_source, "db", "mysql", "blog.sql"));
    }

    [Fact]
    public void The_manifest_keeps_the_databases()
    {
        var header = new SetManifestHeader
        {
            RunId = "r",
            TaskId = "t",
            TaskName = "Docs",
            SetName = "Docs 2026-11-01",
            BackupType = BackupTypes.Full,
            StartedAt = Start,
            Computer = "TESTPC",
            Status = RunStatuses.Success,
            Databases =
            [
                new ManifestDatabase { Engine = DbEngines.MariaDb, Name = "shop", File = "db/mariadb/shop.sql", Server = "127.0.0.1:3306", Bytes = 10, Sha256 = "ab", Ok = true },
                new ManifestDatabase { Engine = DbEngines.MariaDb, Name = null, File = "db/mariadb/_users.sql", Server = "127.0.0.1:3306" },
                new ManifestDatabase { Engine = DbEngines.MariaDb, Name = "gone", Server = "127.0.0.1:3306", Ok = false, Error = "not there" },
            ],
        };
        using var stream = new MemoryStream();
        SetManifest.Write(stream, header, []);
        stream.Position = 0;

        var read = SetManifest.ReadHeader(stream);

        Assert.Equal(3, read.Databases.Count);
        Assert.Equal("shop", read.Databases[0].Name);
        Assert.Equal(10, read.Databases[0].Bytes);
        Assert.True(read.Databases[0].Ok);
        Assert.True(read.Databases[1].IsUsers);
        Assert.Null(read.Databases[1].Ok);
        Assert.Null(read.Databases[1].Sha256);
        Assert.Null(read.Databases[2].File);
        Assert.Equal("not there", read.Databases[2].Error);
    }

    [Theory]
    [InlineData("shop", "shop")]
    [InlineData("old site", "old_site")]
    [InlineData("сайт", "____")]
    [InlineData("_users", "__users")]
    [InlineData(".hidden", "_.hidden")]
    public void Dump_file_names_are_safe(string database, string expected)
    {
        Assert.Equal(expected, DbTools.FileName(database, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DbTools.UsersFileStem }));
    }

    [Fact]
    public void Dump_file_names_are_unique()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("a_b", DbTools.FileName("a b", used));
        Assert.Equal("a_b_2", DbTools.FileName("a-b".Replace('-', '_'), used));
        Assert.Equal("A_B_3", DbTools.FileName("A B", used));
    }

    [Theory]
    [InlineData("postgresql", "--\n-- PostgreSQL database dump complete\n--\n\n", true)]
    [InlineData("postgresql", "--\n-- PostgreSQL database dump complete\n--\n\n\\unrestrict Xyz\n\n", true)]
    [InlineData("postgresql", "--\n-- PostgreSQL database cluster dump complete\n--\n\n", true)]
    [InlineData("postgresql", "--\n-- PostgreSQL database dump complete\n--\nCREATE TABLE x();\n", false)]
    [InlineData("postgresql", "CREATE TABLE x();\n", false)]
    [InlineData("mysql", "INSERT ...;\n-- Dump completed on 2026-11-01 10:00:00\n", true)]
    [InlineData("mariadb", "INSERT ...;\r\n-- Dump completed on 2026-11-01 10:00:00\r\n\r\n", true)]
    [InlineData("mysql", "INSERT ...;\n", false)]
    [InlineData("mysql", "-- Dump completed\n-- CUSTOS: THIS DUMP IS INCOMPLETE: lost\n", false)]
    public void End_lines(string engine, string tail, bool complete)
    {
        Assert.Equal(complete, DumpCheck.HasEndLine(engine, Encoding.UTF8.GetBytes(tail)));
    }

    [Fact]
    public void Restore_commands_keep_the_database_name_and_the_selected_server()
    {
        var mysql = new ManifestDatabase { Engine = DbEngines.MariaDb, Server = "localhost:3307", Name = "shop" };
        var postgres = new ManifestDatabase { Engine = DbEngines.PostgreSql, Server = "localhost:5432", Name = "dbname=shop" };
        var readme = DumpReadme.Build(new SetManifestHeader(), _temp.Path,
            [(mysql, _temp.Combine("shop.sql"), true), (postgres, _temp.Combine("second.sql"), true)]);

        Assert.DoesNotContain(Messages.MixedCaptureResult, readme, StringComparison.Ordinal);
        Assert.Contains("mariadb --protocol=TCP -h localhost -P 3307", readme, StringComparison.Ordinal);
        Assert.Contains("psql -h localhost -p 5432 -U postgres -d \"dbname='dbname=shop'\"", readme, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("shop", "shop")]
    [InlineData("old site", "old site")]
    [InlineData("dbname=shop", "dbname='dbname=shop'")]
    [InlineData("postgres://localhost/shop", "dbname='postgres://localhost/shop'")]
    [InlineData("postgresql:///shop", "dbname='postgresql:///shop'")]
    [InlineData(@"name=a'b\c", @"dbname='name=a\'b\\c'")]
    public void PostgreSQL_database_names_remain_literal(string name, string expected) =>
        Assert.Equal(expected, DbTools.PostgresDatabaseArgument(name));

    [Fact]
    public void Running_process_identifies_the_engine_when_clients_share_one_folder()
    {
        MakeTools(_temp.Path, "bin", "pg_dump", "mariadb-dump", "mysqldump");
        string bin = _temp.Combine("bin");
        Assert.Equal(DbEngines.PostgreSql, DbServerFinder.Describe(bin, DbEngines.PostgreSql)!.Engine);
        Assert.Equal(DbEngines.MariaDb, DbServerFinder.Describe(bin, DbEngines.MariaDb)!.Engine);
        Assert.Equal(DbEngines.MySql, DbServerFinder.Describe(bin, DbEngines.MySql)!.Engine);
    }

    [Fact]
    public void Folders_of_panels_and_installers_are_found()
    {
        string drive = _temp.Combine("C");
        MakeTools(drive, "OSPanel/modules/MySQL-8.0/bin", "mysqldump", "mysql", "mysqld");
        MakeTools(drive, "OSPanel/modules/MariaDB-11.4/bin", "mariadb-dump", "mariadb", "mysqldump", "mysql");
        MakeTools(drive, "OSPanel/modules/PostgreSQL-17/bin", "pg_dump", "pg_dumpall", "psql");
        MakeTools(drive, "OSPanel/data/MySQL-8.0/bin", "mysqldump", "mysql");
        MakeTools(drive, "Program Files/PostgreSQL/16/bin", "pg_dump", "pg_dumpall", "psql");
        MakeTools(drive, "Tools/laragon/bin/mysql/mysql-8.0.30-winx64/bin", "mysqldump", "mysql");
        MakeTools(drive, "Games/mysql/bin", "notes");

        var found = DbServerFinder.Scan([drive], TestContext.Current.CancellationToken);

        Assert.Equal(5, found.Count);
        Assert.Contains(found, f => f.Engine == DbEngines.MySql && f.Version == "8.0" && f.BinDir.EndsWith(Path.Combine("MySQL-8.0", "bin"), StringComparison.Ordinal));
        Assert.Contains(found, f => f.Engine == DbEngines.MariaDb && f.Version == "11.4");
        Assert.Contains(found, f => f.Engine == DbEngines.PostgreSql && f.Version == "17");
        Assert.Contains(found, f => f.Engine == DbEngines.PostgreSql && f.Version == "16");
        Assert.Contains(found, f => f.Engine == DbEngines.MySql && f.Version == "8.0.30");
        Assert.DoesNotContain(found, f => f.BinDir.Contains("data", StringComparison.Ordinal));
    }

    private static void MakeTools(string root, string folder, params string[] tools)
    {
        string path = Path.Combine([root, .. folder.Split('/')]);
        Directory.CreateDirectory(path);
        foreach (string tool in tools)
        {
            File.WriteAllText(Path.Combine(path, DbTools.ExeName(tool)), string.Empty);
        }
    }

    private TaskDefinition NewTask(string format) => new()
    {
        Name = "Docs",
        BackupType = BackupTypes.Full,
        Sources = [new TaskSource { Path = _source }],
        Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = _backup }],
        DbServers = [new TaskDatabaseServer { Engine = DbEngines.MySql, BinDir = _temp.Path, CredentialId = "root-account" }],
        Vss = new VssOptions { Enabled = false },
        Copy = new CopyOptions { ReadRetries = 0 },
        Archive = new ArchiveOptions { Format = format },
    };

    private ArchiveAccess Access() => new(_platform.Archives, null);

    private BackupResult Run(TaskDefinition task, DateTimeOffset startedAt,
        Action<TaskDefinition, CancellationToken>? guard = null, CancellationToken? cancellation = null)
    {
        var engine = new BackupEngine(_platform, _store, _log);
        using var gate = new PauseGate();
        return engine.Run(new BackupRequest
        {
            Task = task, WorkspaceDatabaseGuard = guard,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual,
            StartedAt = startedAt,
            TimeZone = TimeZoneInfo.Utc,
        }, gate, cancellation ?? TestContext.Current.CancellationToken);
    }

    // Skip must preserve even an older file. Only explicit overwrite may replace a newer file.
    private static DateTime ExistingFileTime(RestoreExisting existing) =>
        Start.AddDays(existing == RestoreExisting.Skip ? -1 : 1).UtcDateTime;

    private RestoreResult Restore(IReadOnlyList<StoredSet> sets, StoredSet set, string? target, string? dumpsFolder,
        RestoreExisting existing = RestoreExisting.Overwrite) =>
        new RestoreEngine(_log).Run(
            new RestoreRequest { Sets = sets, Set = set, TargetFolder = target, DumpsFolder = dumpsFolder, Existing = existing, Access = Access() },
            TestContext.Current.CancellationToken);

    private Dictionary<string, string> Unpack(StoredSet set)
    {
        using var reader = Access().Open(set);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffers = new Dictionary<int, MemoryStream>();
        reader.Extract(
            [.. reader.Entries.Where(e => !e.IsFolder).Select(e => e.Index)],
            e => buffers[e.Index] = new MemoryStream(),
            (e, outcome) => result[ArchivePaths.ToWindows(e.Path)] = Encoding.UTF8.GetString(buffers[e.Index].ToArray()),
            TestContext.Current.CancellationToken);
        return result;
    }

    private static SetManifestHeader ReadHeader(string set)
    {
        using var stream = File.OpenRead(Path.Combine(set, SetManifest.FileName));
        return SetManifest.ReadHeader(stream);
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(parts));

    private static string Sha256(string text) => SetManifest.ToHex(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
