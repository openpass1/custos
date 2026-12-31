using System.Formats.Tar;
using System.Text;
using Custos.Core.Agent;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Tests;

/// <summary>Tasks with a Linux server as source (CUSTOS-remote-pull.md 4.3–4.5), against <see cref="FakeLinuxServer"/>.</summary>
public sealed class RemoteBackupTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private readonly MemoryFileStateStore _store = new();
    private readonly TestLog _log = new();
    private readonly FakeLinuxServer _server = new();

    public RemoteBackupTests()
    {
        _platform.SshOverride = _server;
        _platform.SshKeySeeds["key"] = SshKeys.NewSeed();
        long dayAgo = _server.Now - 86400;
        _server.AddFile("/var/www/site/index.php", "v1", dayAgo);
        _server.AddFile("/var/www/site/Logo.png", "big L", dayAgo);
        _server.AddFile("/var/www/site/logo.png", "small l", dayAgo);
        _server.AddFile("/var/www/old.txt", "old", dayAgo);
        _server.AddLink("/var/www/current", "site", dayAgo);
        _server.AddFile("/etc/nginx/nginx.conf", "worker_processes 1;", dayAgo);
        _server.Databases[DbEngines.MariaDb] = ["site_db"];
    }

    public void Dispose() => _temp.Dispose();

    public static TheoryData<string> Formats => [ArchiveFormats.Zip, ArchiveFormats.None];

    [Theory]
    [MemberData(nameof(Formats))]
    public void Full_then_incremental_copies_restore_every_date_into_tars(string format)
    {
        var task = Task(format);
        var first = Run(task, Start);
        Assert.True(first.Status == RunStatuses.Success, Log());
        Assert.Equal(BackupTypes.Full, first.BackupType);
        Assert.Contains(_server.Commands, c => c == "tar-since 0 gzip");
        Assert.Contains(first.Databases, d => d.Name == "site_db" && d.Ok);
        Assert.Equal(6, first.Remote!.FilesChanged);

        // An hour later on the server: one file changed, one deleted, one new.
        _server.Now += 3600;
        _server.AddFile("/var/www/site/index.php", "v2");
        _server.Delete("/var/www/old.txt");
        _server.AddFile("/var/www/site/new.txt", "new");
        _server.Commands.Clear();
        var second = Run(task, Start.AddDays(1));
        Assert.True(second.Status == RunStatuses.Success, Log());
        Assert.Equal(BackupTypes.Incremental, second.BackupType);
        Assert.Contains(_server.Commands, c => c == $"tar-since {_server.Now - 3600 - BackupEngine.RemoteOverlapSeconds} gzip");
        Assert.Equal(2, second.Remote!.FilesChanged);
        Assert.Equal(1, second.Remote.FilesDeleted);

        var sets = Sets(task);
        var latest = Restore(sets, second.SetName!);
        var www = ReadTar(Path.Combine(latest, "var-www.tar"));
        Assert.Equal("v2", www["var/www/site/index.php"]);
        Assert.Equal("new", www["var/www/site/new.txt"]);
        Assert.Equal("big L", www["var/www/site/Logo.png"]);
        Assert.Equal("small l", www["var/www/site/logo.png"]);
        Assert.Equal("-> site", www["var/www/current"]);
        Assert.False(www.ContainsKey("var/www/old.txt"));
        Assert.Equal("worker_processes 1;", ReadTar(Path.Combine(latest, "etc-nginx.tar"))["etc/nginx/nginx.conf"]);
        Assert.StartsWith("-- dump of mariadb site_db", File.ReadAllText(Path.Combine(latest, "db", "mariadb", "site_db.sql")), StringComparison.Ordinal);
        string readme = File.ReadAllText(Path.Combine(latest, "README.txt"));
        Assert.Contains("tar -xpf var-www.tar -C /", readme, StringComparison.Ordinal);
        Assert.Contains("mkdir -p /root/old-etc && tar -xpf etc-nginx.tar -C /root/old-etc", readme, StringComparison.Ordinal);
        Assert.Contains("mariadb site_db < db/mariadb/site_db.sql", readme, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', readme);

        var full = ReadTar(Path.Combine(Restore(sets, first.SetName!), "var-www.tar"));
        Assert.Equal("v1", full["var/www/site/index.php"]);
        Assert.Equal("old", full["var/www/old.txt"]);
        Assert.False(full.ContainsKey("var/www/site/new.txt"));
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void An_early_manifest_lists_the_files_before_the_tar_and_restore_still_takes_them_from_the_tar(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        if (format == ArchiveFormats.Zip)
        {
            // Exercise the same ordering on hosts without a native 7-Zip library.
            _platform.ArchivesOverride = new NameSortingArchives(_platform.Archives);
        }
        var task = Task(format);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _server.Now += 3600;
        _server.AddFile("/var/www/site/index.php", "v2");
        var second = Run(task, Start.AddDays(1));
        Assert.True(second.Status == RunStatuses.Success, Log());

        var sets = Sets(task);
        Assert.All(sets, set => Assert.False(SetCatalog.IsIncomplete(set.Header)));
        var www = ReadTar(Path.Combine(Restore(sets, second.SetName!), "var-www.tar"));
        Assert.Equal("v2", www["var/www/site/index.php"]);
        Assert.Equal("old", www["var/www/old.txt"]);
    }

    [Fact]
    public void An_old_SevenZip_without_its_required_tar_is_incomplete_even_without_file_digests()
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        _server.Databases.Clear();
        var task = Task(ArchiveFormats.SevenZip);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var original = Assert.Single(Sets(task));
        string text;
        using (var reader = new ArchiveAccess(_platform.Archives, null).Open(original))
        using (var manifest = SetCatalog.ExtractManifest(reader, TestContext.Current.CancellationToken))
        {
            Assert.NotNull(manifest);
            text = Encoding.UTF8.GetString(manifest.ToArray());
        }
        SevenZipCheck.RewriteTextArchive(_platform.Archives, original.Location,
            new Dictionary<string, string> { [SetManifest.FileName] = text });
        Assert.True(SetCatalog.IsIncomplete(Assert.Single(Sets(task)).Header));
        _server.Now += 3600;
        _server.AddFile("/var/www/site/index.php", "v2");
        task.Verify.StoredEveryDays = 1;
        var next = Run(task, Start.AddDays(1));
        Assert.Equal(BackupTypes.Full, next.BackupType);
        Assert.Contains(next.Verify.Checks, item => item.RunId == original.Header.RunId && !item.Ok);
    }

    [Fact]
    public void A_differential_copy_takes_what_changed_since_the_full_one()
    {
        var task = Task(ArchiveFormats.Zip);
        task.BackupType = BackupTypes.Differential;
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        long fullNow = _server.Now;
        _server.Now += 3600;
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(1)).Status);
        _server.Now += 3600;
        _server.Commands.Clear();

        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(2)).Status);

        Assert.Contains(_server.Commands, c => c == $"tar-since {fullNow - BackupEngine.RemoteOverlapSeconds} gzip");
    }

    [Fact]
    public void A_deletion_without_new_files_or_dumps_still_has_a_restorable_date()
    {
        _server.Databases.Clear();
        var task = Task(ArchiveFormats.None);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _server.Now += 3600;
        _server.Delete("/var/www/old.txt");
        var next = Run(task, Start.AddDays(1));
        Assert.True(next.Status == RunStatuses.Success, Log());
        Assert.False(next.NothingToDo);
        Assert.Equal(1, next.Remote!.FilesDeleted);
        var www = ReadTar(Path.Combine(Restore(Sets(task), next.SetName!), "var-www.tar"));
        Assert.False(www.ContainsKey("var/www/old.txt"));
        Assert.Equal("v1", www["var/www/site/index.php"]);
        _server.Now += 3600;
        Assert.True(Run(task, Start.AddDays(2)).NothingToDo);
    }

    [Theory]
    [InlineData("root")]
    [InlineData("exclude")]
    [InlineData("moved-directory")]
    [InlineData("clock")]
    public void Old_files_that_cannot_be_inherited_are_taken_again(string change)
    {
        var task = Task(ArchiveFormats.Zip);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _server.Commands.Clear();
        _server.Now += change == "clock" ? -3600 : 3600;
        if (change == "root")
        {
            _server.Roots.Add("/srv");
        }

        if (change is "root" or "exclude")
        {
            _server.ConfigSha256 = new string('b', 64);
        }

        string path = change == "root" ? "/srv/file.txt" : "/var/www/moved/file.txt";
        _server.AddFile(path, "old content", _server.Now - 86400);
        var next = Run(task, Start.AddDays(1));
        Assert.True(next.Status is RunStatuses.Success or RunStatuses.Warning, Log());
        Assert.Equal(BackupTypes.Full, next.BackupType);
        Assert.Contains("tar-since 0 gzip", _server.Commands);
        string target = Restore(Sets(task), next.SetName!);
        Assert.Equal("old content", ReadTar(Path.Combine(target, change == "root" ? "srv.tar" : "var-www.tar"))[path[1..]]);
    }

    [Theory]
    [InlineData("/srv/../etc")]
    [InlineData("/srv/.")]
    [InlineData("/srv//www")]
    [InlineData("//srv")]
    public void The_setup_rejects_the_same_ambiguous_paths_as_the_helper(string path)
    {
        Assert.NotNull(HelperSetup.Problem(new RemoteHelperSettings { Roots = [path] }));
        Assert.NotNull(HelperSetup.Problem(new RemoteHelperSettings { Roots = ["/srv"], Excludes = [path] }));
        Assert.Null(HelperSetup.Problem(new RemoteHelperSettings { Roots = ["/srv/сайт 1/"] }));
    }

    [Theory]
    [InlineData(ArchiveFormats.None, "/etc/nginx", 1)]
    [InlineData(ArchiveFormats.Zip, "/etc/nginx", 0)]
    [InlineData(ArchiveFormats.Zip, "/etc/nginx/nginx.conf", 0)]
    public void A_valid_tar_with_a_missing_root_or_a_silently_omitted_file_is_not_a_good_set(string format, string path, int exitCode)
    {
        var task = Task(format);
        _server.OmitFromTar = path;
        _server.TarExit = (exitCode, string.Empty);
        var result = Run(task, Start);
        Assert.True(result.Status == RunStatuses.Error, Log());
        Assert.Empty(Sets(task));
    }

    [Fact]
    public void A_skipped_root_is_not_a_mass_deletion()
    {
        var task = Task(ArchiveFormats.Zip);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _server.Now += 3600;
        _server.Delete("/etc/nginx/nginx.conf");
        _server.Delete("/etc/nginx");
        var result = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains("/etc/nginx", Log(), StringComparison.Ordinal);
        Assert.Single(Sets(task));
    }

    [Fact]
    public void A_missing_increment_never_restores_a_same_size_file_from_an_older_date()
    {
        var task = Task(ArchiveFormats.None);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _server.Now += 3600;
        // Outside the ten-minute overlap, so the third tar cannot contain this version.
        _server.AddFile("/var/www/site/index.php", "v2", _server.Now - 1800);
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(1)).Status);
        _server.Now += 3600;
        _server.AddFile("/var/www/new.txt", "latest");
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(2)).Status);
        var sets = Sets(task);
        File.Delete(Path.Combine(sets[1].Location, BackupEngine.RemoteTarName));

        string target = _temp.Combine("Restored");
        var result = new RestoreEngine(_log).Run(
            new RestoreRequest { Sets = sets, Set = sets[^1], TargetFolder = target, Access = new ArchiveAccess(_platform.Archives, null) },
            TestContext.Current.CancellationToken);
        Assert.Equal(RunStatuses.Error, result.Status);
        var www = ReadTar(Path.Combine(target, "var-www.tar"));
        Assert.False(www.ContainsKey("var/www/site/index.php"));
        Assert.Equal("latest", www["var/www/new.txt"]);
    }

    [Fact]
    public void A_changed_key_of_the_server_stops_the_run_and_nothing_is_read()
    {
        var task = Task(ArchiveFormats.Zip);
        _server.HostKey = "SHA256:" + new string('B', 43);

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(_server.Commands);
        Assert.Single(_server.PinnedKeys);
        Assert.Empty(Sets(task));
    }

    [Fact]
    public void A_server_out_of_reach_is_tried_three_times()
    {
        var task = Task(ArchiveFormats.Zip);
        _server.Unreachable = 2;
        Assert.True(Run(task, Start).Status == RunStatuses.Success, Log());
        Assert.Equal(3, _server.PinnedKeys.Count);

        _server.Unreachable = 3;
        var result = Run(task, Start.AddDays(1));

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains("3", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_task_without_a_pinned_key_does_not_connect()
    {
        var task = Task(ArchiveFormats.Zip);
        task.Sources[0].HostKeySha256 = null;

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(_server.PinnedKeys);
    }

    [Fact]
    public void An_incompatible_custos_helper_is_an_error_and_an_older_one_a_warning()
    {
        var task = Task(ArchiveFormats.Zip);
        _server.Protocol = 2;
        Assert.Equal(RunStatuses.Error, Run(task, Start).Status);

        _server.Protocol = HelperScript.Protocol;
        _server.HelperVersion = "0.9.0";
        Assert.Equal(RunStatuses.Warning, Run(task, Start.AddDays(1)).Status);
    }

    [Fact]
    public void A_failed_dump_makes_the_run_an_error_but_the_set_is_kept_and_the_next_run_starts_from_the_last_good_one()
    {
        var task = Task(ArchiveFormats.Zip);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        long goodNow = _server.Now;
        _server.Now += 3600;
        _server.BrokenDumps.Add("site_db");
        var broken = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Error, broken.Status);
        Assert.Contains(broken.Databases, d => d.Name == "site_db" && !d.Ok);
        var sets = Sets(task);
        Assert.Equal(2, sets.Count);
        string target = _temp.Combine("Partial");
        var restored = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Sets = sets, Set = sets.Single(s => s.Header.SetName == broken.SetName),
            TargetFolder = target, Access = new ArchiveAccess(_platform.Archives, null),
        }, TestContext.Current.CancellationToken);
        Assert.True(restored.SourceIncomplete);
        Assert.Equal(RunStatuses.Warning, restored.Status);
        string guide = File.ReadAllText(Path.Combine(target, "README.txt"));
        Assert.Contains(Messages.RestoreSetIncomplete, guide, StringComparison.Ordinal);
        Assert.DoesNotContain("mariadb site_db < db/mariadb/site_db.sql", guide, StringComparison.Ordinal);

        _server.BrokenDumps.Clear();
        _server.Now += 3600;
        _server.Commands.Clear();
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(2)).Status);
        Assert.Contains(_server.Commands, c => c == $"tar-since {goodNow - BackupEngine.RemoteOverlapSeconds} gzip");
    }

    private const string SkippedName = "custos-helper: warning: skipped database with an unsupported name: PRIVATE\\ DB";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void All_databases_requires_a_complete_inventory_before_opening_a_set(bool withExclusion)
    {
        var task = Task(ArchiveFormats.Zip);
        if (withExclusion)
        {
            task.Sources[0].Databases = new RemoteDatabaseChoice { Exclude = ["mariadb/old_db"] };
        }

        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        long goodNow = _server.Now;
        _server.Now += 3600;
        _server.Commands.Clear();
        _server.DatabaseReplies["db-list mariadb"] = ("site_db\n"u8.ToArray(), 0, SkippedName);

        var failed = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Error, failed.Status);
        Assert.Contains(Messages.RemoteDbListPartial, Log(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", Log(), StringComparison.Ordinal);
        Assert.Single(Sets(task));
        Assert.DoesNotContain(_server.Commands, c => c.StartsWith("tar-since", StringComparison.Ordinal)
            || c.StartsWith("db-dump ", StringComparison.Ordinal) || c.StartsWith("db-users ", StringComparison.Ordinal));

        _server.DatabaseReplies.Clear();
        _server.Now += 3600;
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(2)).Status);
        Assert.Contains(_server.Commands, c => c == $"tar-since {goodNow - BackupEngine.RemoteOverlapSeconds} gzip");
    }

    [Fact]
    public void Explicit_selection_accepts_the_v1_warning_repeated_by_db_dump_and_warns_once()
    {
        var task = Task(ArchiveFormats.Zip);
        task.Sources[0].Databases = new RemoteDatabaseChoice { AllDatabases = false, Include = ["mariadb/site_db"] };
        string warnings = SkippedName + "\n" + SkippedName + "\n";
        _server.DatabaseReplies["db-list mariadb"] = ("site_db\nother_db\n"u8.ToArray(), 0, warnings);
        string sql = FakeLinuxServer.SqlOf(DbEngines.MariaDb, "site_db");
        _server.DatabaseReplies["db-dump mariadb site_db gzip"] = (FakeLinuxServer.Gzip(Encoding.UTF8.GetBytes(sql)), 0, warnings);

        var result = Run(task, Start);

        Assert.True(result.Status == RunStatuses.Warning, Log());
        Assert.Equal(1, result.Warnings);
        Assert.True(Assert.Single(result.Databases).Ok);
        Assert.Contains(Messages.Format(Messages.RemoteDbNamesSkipped, "MariaDB"), Log(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", Log(), StringComparison.Ordinal);
        Assert.Equal(sql, File.ReadAllText(Path.Combine(Restore(Sets(task), result.SetName!), "db", "mariadb", "site_db.sql")));
    }

    [Theory]
    [InlineData("site_db\n", 1, "")]
    [InlineData("site_db\n", 2, SkippedName)]
    [InlineData("site_db\n", 0, "PRIVATE")]
    [InlineData("site_db\n", 0, SkippedName + "\nunknown error")]
    [InlineData("site_db\n", 0, "custos-helper: warning: skipped database with an unsupported name: ")]
    [InlineData("site_db", 0, "")]
    [InlineData("site_db\n\n", 0, "")]
    [InlineData("site_db\nsite_db\n", 0, "")]
    [InlineData("site_db\n-PRIVATE\n", 0, "")]
    [InlineData("site_db\nPRIVATE DB\n", 0, "")]
    public void Invalid_inventory_is_rejected_even_for_selected_databases(string output, int exit, string errors)
    {
        var task = Task(ArchiveFormats.Zip);
        task.Sources[0].Databases = new RemoteDatabaseChoice { AllDatabases = false, Include = ["mariadb/site_db"] };
        _server.DatabaseReplies["db-list mariadb"] = (Encoding.UTF8.GetBytes(output), exit, errors);

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains(Messages.RemoteDbListFailed, Log(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", Log(), StringComparison.Ordinal);
        Assert.Empty(Sets(task));
    }

    [Theory]
    [InlineData("stderr")]
    [InlineData("exit")]
    [InlineData("no-sql-end")]
    [InlineData("truncated-gzip")]
    [InlineData("damaged-gzip")]
    [InlineData("new-skip")]
    [InlineData("users-skip")]
    public void Every_dump_requires_valid_sql_gzip_and_command_status(string failure)
    {
        var task = Task(ArchiveFormats.Zip);
        bool users = failure == "users-skip";
        if (users)
        {
            task.Sources[0].Databases = new RemoteDatabaseChoice { AllDatabases = false, Include = ["mariadb/site_db"] };
            _server.DatabaseReplies["db-list mariadb"] = ("site_db\n"u8.ToArray(), 0, SkippedName);
        }

        string sql = FakeLinuxServer.SqlOf(DbEngines.MariaDb, users ? "_users" : "site_db", complete: failure != "no-sql-end");
        byte[] gzip = FakeLinuxServer.Gzip(Encoding.UTF8.GetBytes(sql));
        if (failure == "truncated-gzip")
        {
            gzip = gzip[..^1];
        }
        else if (failure == "damaged-gzip")
        {
            gzip[^8] ^= 1;
        }

        string errors = failure switch
        {
            "stderr" or "exit" => "PRIVATE",
            "new-skip" or "users-skip" => SkippedName,
            _ => string.Empty,
        };
        _server.DatabaseReplies[users ? "db-users mariadb gzip" : "db-dump mariadb site_db gzip"] = (gzip, failure == "exit" ? 1 : 0, errors);

        var result = Run(task, Start);

        Assert.True(result.Status == RunStatuses.Error, Log());
        Assert.DoesNotContain("PRIVATE", Log(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_users_dump_cannot_replace_all_previous_databases_of_one_engine(bool engineGone)
    {
        var task = Task(ArchiveFormats.Zip);
        _server.Databases[DbEngines.PostgreSql] = ["site_db"];
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _server.Now += 3600;
        if (engineGone)
        {
            _server.Databases.Remove(DbEngines.MariaDb);
        }
        else
        {
            _server.Databases[DbEngines.MariaDb].Clear();
        }

        var result = Run(task, Start.AddDays(1));

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains(Messages.Format(Messages.RemoteDbListDisappeared, "MariaDB"), Log(), StringComparison.Ordinal);
        Assert.Single(Sets(task));
        task.Sources[0].Databases = new RemoteDatabaseChoice { Exclude = ["mariadb/site_db"] };
        _server.Now += 3600;
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(2)).Status);
    }

    [Fact]
    public void The_wizard_preserves_verified_names_when_all_databases_would_fail()
    {
        using var session = _server.Connect(new SshTarget("host", 22, "custos", [], _server.HostKey), TestContext.Current.CancellationToken);
        var helper = new HelperClient(session);
        var info = helper.Info(TestContext.Current.CancellationToken);
        _server.DatabaseReplies["db-list mariadb"] = ("site_db\n"u8.ToArray(), 0, SkippedName);

        var all = new RemoteTestResult();
        RemoteDatabaseCheck.Read(helper, info, null, all, TestContext.Current.CancellationToken);
        Assert.Equal("MariaDB: " + Messages.RemoteDbListPartial, all.Error);
        Assert.Equal(["site_db"], Assert.Single(all.Databases).Names);
        Assert.Equal(Messages.RemoteDbListPartial, all.Databases[0].Error);

        var selected = new RemoteDatabaseChoice { AllDatabases = false, Include = ["mariadb/site_db"] };
        var only = new RemoteTestResult();
        RemoteDatabaseCheck.Read(helper, info, selected, only, TestContext.Current.CancellationToken);
        Assert.Null(only.Error);
        Assert.Equal(Messages.Format(Messages.RemoteDbNamesSkipped, "MariaDB"), only.Warnings);

        selected.Include.Add("postgresql/site_db");
        var missing = new RemoteTestResult();
        RemoteDatabaseCheck.Read(helper, info, selected, missing, TestContext.Current.CancellationToken);
        Assert.Equal(Messages.RemoteDbSelectionMissing, missing.Error);

        _server.DatabaseReplies["db-list mariadb"] = ("site_db\n"u8.ToArray(), 1, "PRIVATE");
        var broken = new RemoteTestResult();
        RemoteDatabaseCheck.Read(helper, info, null, broken, TestContext.Current.CancellationToken);
        Assert.Equal("MariaDB: " + Messages.RemoteDbListFailed, broken.Error);
        Assert.Empty(Assert.Single(broken.Databases).Names);
    }

    [Fact]
    public void The_Bash_job_restores_the_last_root_and_the_last_selected_database_and_detects_a_missing_root()
    {
        var task = Task(ArchiveFormats.Zip);
        _server.Roots.Add("/srv/wiki");
        _server.AddFile("/srv/wiki/index.txt", "wiki");
        string[] selected = ["alpha", "bravo", "charlie", "delta", "echo"];
        _server.Databases[DbEngines.MariaDb] = ["other", .. selected];
        task.Sources[0].Helper = new RemoteHelperSettings
        {
            Roots = [.. _server.Roots], DbEngines = [DbEngines.MariaDb],
            // Exclusions are server-side. The real Bash test verifies all four against actual files.
            Excludes = ["/var/www/*/cache", "/var/www/tmp", "/etc/nginx/*.bak", "/srv/wiki/logs"],
        };
        task.Sources[0].Databases = new RemoteDatabaseChoice
        {
            AllDatabases = false,
            Include = [.. selected.Select(db => RemoteDatabaseChoice.Key(DbEngines.MariaDb, db))],
        };
        var result = Run(task, Start);
        Assert.True(result.Status == RunStatuses.Success, Log());
        Assert.Equal(selected, result.Databases.Select(db => db.Name));
        string target = Restore(Sets(task), result.SetName!);
        Assert.Equal("v1", ReadTar(Path.Combine(target, "var-www.tar"))["var/www/site/index.php"]);
        Assert.Equal("worker_processes 1;", ReadTar(Path.Combine(target, "etc-nginx.tar"))["etc/nginx/nginx.conf"]);
        Assert.Equal("wiki", ReadTar(Path.Combine(target, "srv-wiki.tar"))["srv/wiki/index.txt"]);
        string dumps = Path.Combine(target, "db", DbEngines.MariaDb);
        foreach (string db in selected)
        {
            Assert.Equal(FakeLinuxServer.SqlOf(DbEngines.MariaDb, db), File.ReadAllText(Path.Combine(dumps, db + ".sql")));
        }
        Assert.False(File.Exists(Path.Combine(dumps, "other.sql")));
        _server.Roots.RemoveAt(2);
        _server.Commands.Clear();
        _server.Now += 3600;
        var incomplete = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Error, incomplete.Status);
        Assert.Contains(Messages.RemoteSourceMismatch, Log(), StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Commands, c => c.StartsWith("tar-", StringComparison.Ordinal));
        Assert.Single(Sets(task));
    }

    [Fact]
    public void The_databases_ticked_in_the_wizard_are_dumped_and_the_rest_is_named_in_the_log()
    {
        _server.Databases[DbEngines.MariaDb] = ["site_db", "shop_db", "old_db"];
        var task = Task(ArchiveFormats.Zip);

        // «All databases» with one unticked: the others are dumped, new ones too.
        task.Sources[0].Databases = new RemoteDatabaseChoice { Exclude = ["mariadb/old_db"] };
        var all = Run(task, Start);
        Assert.Equal(RunStatuses.Success, all.Status);
        Assert.Equal(["site_db", "shop_db"], all.Databases.Select(d => d.Name));
        Assert.Contains(Messages.Format(Messages.RemoteDbNotChosen, "MariaDB vps.example.org", "old_db"), Log(), StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Commands, c => c.StartsWith("db-dump mariadb old_db", StringComparison.Ordinal));

        // «Selected databases»: only the ticked ones; a database made since is named, not dumped.
        _server.Databases[DbEngines.MariaDb].Add("new_db");
        task.Sources[0].Databases = new RemoteDatabaseChoice { AllDatabases = false, Include = ["mariadb/shop_db"] };
        _server.Now += 3600;
        var only = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Success, only.Status);
        Assert.Equal(["shop_db"], only.Databases.Select(d => d.Name));
        Assert.Contains(Messages.Format(Messages.RemoteDbNotChosen, "MariaDB vps.example.org", "site_db, old_db, new_db"), Log(), StringComparison.Ordinal);

        // A ticked database that is gone from the server is an error, like on Windows.
        task.Sources[0].Databases!.Include.Add("mariadb/gone_db");
        _server.Now += 3600;
        var gone = Run(task, Start.AddDays(2));
        Assert.Equal(RunStatuses.Error, gone.Status);
        Assert.Contains(gone.Databases, d => d.Name == "gone_db" && !d.Ok);
        Assert.Contains(gone.Databases, d => d.Name == "shop_db" && d.Ok);
    }

    [Fact]
    public void Losing_the_selected_database_engine_is_an_error_even_when_another_engine_has_that_name()
    {
        var task = Task(ArchiveFormats.Zip);
        task.Sources[0].Databases = new RemoteDatabaseChoice { AllDatabases = false, Include = ["mariadb/site_db"] };
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _server.Now += 3600;
        _server.Databases.Clear();
        _server.Databases[DbEngines.MySql] = ["site_db"];
        _server.Commands.Clear();

        var result = Run(task, Start.AddDays(1));

        Assert.Equal(RunStatuses.Error, result.Status);
        var missing = Assert.Single(result.Databases);
        Assert.Equal(DbEngines.MariaDb, missing.Engine);
        Assert.Equal("site_db", missing.Name);
        Assert.False(missing.Ok);
        Assert.DoesNotContain(_server.Commands, c => c.StartsWith("db-dump ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, "permission denied")]
    [InlineData(1, "")]
    [InlineData(1, "directory skipped")]
    public void An_incomplete_manifest_stops_before_reading_any_payload(int code, string errors)
    {
        var task = Task(ArchiveFormats.Zip);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        _server.Commands.Clear();
        _server.ManifestExit = (code, errors);
        var result = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains(Messages.RemoteListingIncomplete, result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(_server.Commands, c => c.StartsWith("db-dump ", StringComparison.Ordinal) || c.StartsWith("tar-", StringComparison.Ordinal));
        Assert.Single(Sets(task));
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip, BackupTypes.Incremental)]
    [InlineData(ArchiveFormats.None, BackupTypes.Full)]
    [InlineData(ArchiveFormats.Zip, BackupTypes.Differential)]
    public void Losing_only_one_roots_files_keeps_the_last_good_chain_until_it_returns(string format, string type)
    {
        var task = Task(format);
        task.BackupType = type;
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var good = _store.GetBackupState(task.Id);
        _server.Delete("/etc/nginx/nginx.conf");
        _server.AddFile("/var/www/site/new.txt", "a different volume");
        for (int day = 1; day <= 2; day++)
        {
            _server.Now += 3600;
            _server.Commands.Clear();
            var result = Run(task, Start.AddDays(day));
            Assert.Equal(RunStatuses.Error, result.Status);
            Assert.Contains("/etc/nginx", result.ErrorMessage, StringComparison.Ordinal);
            Assert.DoesNotContain(_server.Commands, c => c.StartsWith("tar-", StringComparison.Ordinal));
            Assert.Equal(good, _store.GetBackupState(task.Id));
            Assert.Single(Sets(task));
        }

        _server.AddFile("/etc/nginx/nginx.conf", "restored");
        var recovered = Run(task, Start.AddDays(3));
        Assert.True(recovered.Status == RunStatuses.Success, Log());
        var sets = Sets(task);
        Assert.Equal(2, sets.Count);
        Assert.Equal("worker_processes 1;", ReadTar(Path.Combine(Restore(sets, good.FullSetName!), "etc-nginx.tar"))["etc/nginx/nginx.conf"]);
        Assert.Equal("restored", ReadTar(Path.Combine(Restore(sets, recovered.SetName!), "etc-nginx.tar"))["etc/nginx/nginx.conf"]);
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("tar")]
    public void Missing_gzip_footer_invalidates_even_a_complete_payload(string stream)
    {
        _server.TruncatedStream = stream;
        var task = Task(ArchiveFormats.Zip);
        Assert.Equal(RunStatuses.Error, Run(task, Start).Status);
        Assert.Empty(Sets(task));
        Assert.Null(_store.GetBackupState(task.Id).LastRunId);
    }

    [Theory]
    [InlineData("added")]
    [InlineData("type")]
    [InlineData("link")]
    [InlineData("size")]
    [InlineData("directory")]
    [InlineData("warning")]
    [InlineData("stderr")]
    [InlineData("failure")]
    public void A_changed_or_incomplete_tar_is_never_the_next_base(string change)
    {
        var task = Task(ArchiveFormats.Zip);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var first = _store.GetBackupState(task.Id);
        _server.Now += 3600;
        _server.AddLink("/var/www/current", "site");
        _server.AddFile("/var/www/old.txt", "new");
        _server.BeforeTar = () =>
        {
            switch (change)
            {
                case "added": _server.AddFile("/var/www/extra.txt", "extra"); break;
                case "type": _server.AddLink("/var/www/old.txt", "new"); break;
                case "link": _server.AddLink("/var/www/current", "other"); break;
                case "size": _server.AddFile("/var/www/old.txt", "size changed"); break;
                case "directory": _server.OmitFromTar = "/var/www/site"; break;
                case "warning": _server.TarExit = (1, "file changed as we read it"); break;
                case "stderr": _server.TarExit = (0, "read failed"); break;
                case "failure": _server.TarExit = (2, "read failed"); break;
            }
        };

        Assert.Equal(RunStatuses.Error, Run(task, Start.AddDays(1)).Status);
        Assert.Single(Sets(task));
        Assert.Equal(first, _store.GetBackupState(task.Id));
    }

    [Theory]
    [InlineData("/var/www/../private")]
    [InlineData("/var/www/./bad")]
    [InlineData("/var/www/current/child")]
    public void A_manifest_cannot_escape_or_descend_through_a_link(string path)
    {
        _server.AddFile(path, "unexpected");
        var task = Task(ArchiveFormats.None);
        Assert.Equal(RunStatuses.Error, Run(task, Start).Status);
        Assert.Empty(Sets(task));
    }

    [Theory]
    [InlineData("/var/../etc")]
    [InlineData("/var/www/site")]
    [InlineData("/var/www")]
    public void An_invalid_or_overlapping_root_is_an_error_before_the_scan(string root)
    {
        _server.Roots.Add(root);
        var task = Task(ArchiveFormats.None);
        Assert.Equal(RunStatuses.Error, Run(task, Start).Status);
        Assert.Equal(["info"], _server.Commands);
        Assert.Empty(Sets(task));
    }

    [Fact]
    public void A_different_server_selection_is_not_silently_adopted_on_the_first_run()
    {
        var task = Task(ArchiveFormats.Zip);
        task.Sources[0].Helper = new RemoteHelperSettings { Roots = ["/var/www"], DbEngines = [DbEngines.MariaDb] };
        var result = Run(task, Start);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(Messages.RemoteSourceMismatch, result.ErrorMessage);
        Assert.Equal(["info"], _server.Commands);
        Assert.Empty(Sets(task));
    }

    [Fact]
    public async System.Threading.Tasks.Task Long_diagnostics_are_marked_and_drained()
    {
        using var errors = new MemoryStream(Encoding.UTF8.GetBytes(new string('e', 40000)));
        string message = await SshNetConnector.ReadErrorsAsync(errors);
        Assert.StartsWith("…\n", message, StringComparison.Ordinal);
        Assert.True(message.Length < 17000);
        Assert.Equal(errors.Length, errors.Position);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void A_tar_that_breaks_off_makes_no_set(string format)
    {
        _server.TarCutAfter = 1536;

        var result = Run(Task(format), Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains("connection lost", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(Sets(Task(format)));
    }

    [Fact]
    public void The_memory_guard_stops_a_server_that_sends_faster_than_the_archive_takes_it()
    {
        _server.TarBuffered = HelperClient.DefaultMemoryLimit + 1;

        var result = Run(Task(ArchiveFormats.Zip), Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains(Messages.Format(Messages.RemoteMemoryGuard, "").Split(',')[0], Log(), StringComparison.Ordinal);
    }

    [Fact]
    public void Verification_of_stored_sets_finds_a_damaged_file_inside_the_tar()
    {
        var task = Task(ArchiveFormats.None);
        task.Verify = new VerifyOptions { StoredEveryDays = 1 };
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        string tar = Path.Combine(Sets(task)[0].Location, BackupEngine.RemoteTarName);
        byte[] bytes = File.ReadAllBytes(tar);
        int at = IndexOf(bytes, Encoding.UTF8.GetBytes("worker_processes"));
        bytes[at] = (byte)'W';
        File.WriteAllBytes(tar, bytes);

        var result = Run(task, Start.AddDays(2));

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains("/etc/nginx/nginx.conf", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Bash_restore_compares_whole_tars_with_the_set_date_and_lists_only_restored_files(string format)
    {
        _server.Roots.Add("/srv/wiki");
        _server.AddFile("/srv/wiki/index.txt", "wiki");
        var task = Task(format);
        Assert.True(Run(task, Start).Status == RunStatuses.Success, Log());
        var sets = Sets(task);
        var set = Assert.Single(sets);
        DateTime date = set.Header.StartedAt.UtcDateTime;
        string www = _temp.WriteFile("Restored/var-www.tar", "newer", date.AddDays(1));
        string nginx = _temp.WriteFile("Restored/etc-nginx.tar", "same time", date);
        string wiki = _temp.WriteFile("Restored/srv-wiki.tar", "older", date.AddDays(-1));
        string sql = _temp.WriteFile("Restored/db/mariadb/site_db.sql", "other database", date.AddDays(1));

        RestoreProgress? progress = null;
        var engine = new RestoreEngine(_log, value => progress = value);
        RestoreResult IntoFolder(RestoreExisting existing) => engine.Run(new RestoreRequest
        {
            Sets = sets, Set = set, TargetFolder = _temp.Combine("Restored"), Existing = existing,
            Access = new ArchiveAccess(_platform.Archives, null),
        }, TestContext.Current.CancellationToken);

        var older = IntoFolder(RestoreExisting.OverwriteOlder);
        Assert.True(older.Status == RunStatuses.Success, Log());
        // Five entries under www (including the symlink), nginx.conf and the existing SQL are skipped.
        Assert.Equal(7, older.FilesSkipped);
        Assert.Equal(9, progress!.FilesTotal);
        Assert.Equal(progress.FilesTotal, progress.FilesDone);
        Assert.Equal(2, older.FilesRestored);
        Assert.Equal("newer", File.ReadAllText(www));
        Assert.Equal(date.AddDays(1), File.GetLastWriteTimeUtc(www));
        Assert.Equal("same time", File.ReadAllText(nginx));
        Assert.Equal(date, File.GetLastWriteTimeUtc(nginx));
        Assert.Equal("other database", File.ReadAllText(sql));
        Assert.Equal("wiki", ReadTar(wiki)["srv/wiki/index.txt"]);
        Assert.Equal(FakeLinuxServer.SqlOf(DbEngines.MariaDb, "_users"),
            File.ReadAllText(_temp.Combine("Restored", "db", "mariadb", "_users.sql")));
        string readme = _temp.Combine("Restored", "README.txt");
        string guide = File.ReadAllText(readme);
        Assert.Contains("tar -xpf srv-wiki.tar -C /", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("tar -xpf var-www.tar", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("tar -xpf etc-nginx.tar", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("mariadb site_db <", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("mariadb < db/mariadb/_users.sql", guide, StringComparison.Ordinal);
        Assert.Contains("db/mariadb/_users.sql", guide, StringComparison.Ordinal);

        byte[] notes = "local instructions\r\n"u8.ToArray();
        File.WriteAllBytes(readme, notes);
        File.SetLastWriteTimeUtc(readme, date.AddDays(-1));
        var skip = IntoFolder(RestoreExisting.Skip);
        Assert.True(skip.Status == RunStatuses.Success, Log());
        Assert.Equal(9, skip.FilesSkipped);
        Assert.Equal(9, progress.FilesDone);
        Assert.Equal(100, progress.Percent);
        Assert.Equal(0, skip.FilesRestored);
        Assert.Equal(notes, File.ReadAllBytes(readme));
        Assert.Equal(date.AddDays(-1), File.GetLastWriteTimeUtc(readme));

        var overwrite = IntoFolder(RestoreExisting.Overwrite);
        Assert.True(overwrite.Status == RunStatuses.Success, Log());
        Assert.Equal(0, overwrite.FilesSkipped);
        Assert.Equal(9, overwrite.FilesRestored);
        Assert.Equal("v1", ReadTar(www)["var/www/site/index.php"]);
        Assert.Equal("worker_processes 1;", ReadTar(nginx)["etc/nginx/nginx.conf"]);
        Assert.Equal(FakeLinuxServer.SqlOf(DbEngines.MariaDb, "site_db"), File.ReadAllText(sql));
        guide = File.ReadAllText(readme);
        Assert.Contains("tar -xpf var-www.tar -C /", guide, StringComparison.Ordinal);
        Assert.Contains("mariadb site_db < db/mariadb/site_db.sql", guide, StringComparison.Ordinal);
    }

    [Fact]
    public void Restore_needs_a_folder_and_marks_damaged_files_as_failed()
    {
        var task = Task(ArchiveFormats.None);
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var sets = Sets(task);
        var access = new ArchiveAccess(_platform.Archives, null);
        var toOriginal = new RestoreEngine(_log).Run(new RestoreRequest { Sets = sets, Set = sets[0], Access = access }, TestContext.Current.CancellationToken);
        Assert.Equal(RunStatuses.Error, toOriginal.Status);
        Assert.Equal(Messages.RestoreRemoteNeedsFolder, toOriginal.ErrorMessage);

        string tar = Path.Combine(sets[0].Location, BackupEngine.RemoteTarName);
        byte[] bytes = File.ReadAllBytes(tar);
        bytes[IndexOf(bytes, Encoding.UTF8.GetBytes("small l"))] = (byte)'S';
        File.WriteAllBytes(tar, bytes);
        string target = _temp.Combine("Restored");
        var result = new RestoreEngine(_log).Run(
            new RestoreRequest { Sets = sets, Set = sets[0], TargetFolder = target, Existing = RestoreExisting.Overwrite, Access = access },
            TestContext.Current.CancellationToken);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(1, result.FilesFailed);
        var www = ReadTar(Path.Combine(target, "var-www.tar"));
        Assert.False(www.ContainsKey("var/www/site/logo.png"));
        Assert.Equal("big L", www["var/www/site/Logo.png"]);
        Assert.DoesNotContain("tar -xpf", File.ReadAllText(Path.Combine(target, "README.txt")), StringComparison.Ordinal);
        string prior = _temp.WriteFile("Restored/var-www.tar", "last good copy", sets[0].Header.StartedAt.UtcDateTime.AddDays(-1));
        var retry = new RestoreEngine(_log).Run(
            new RestoreRequest { Sets = sets, Set = sets[0], TargetFolder = target, Existing = RestoreExisting.OverwriteOlder, Access = access },
            TestContext.Current.CancellationToken);
        Assert.Equal(RunStatuses.Error, retry.Status);
        Assert.Equal("last good copy", File.ReadAllText(prior));
    }

    private TaskDefinition Task(string format) => new()
    {
        Id = "11111111-2222-3333-4444-555555555555",
        Name = "Server",
        BackupType = BackupTypes.Incremental,
        Sources =
        [
            new TaskSource
            {
                Kind = SourceKinds.Ssh,
                Host = "vps.example.org",
                Port = 22,
                User = "custos",
                CredentialId = "key",
                HostKeySha256 = "SHA256:" + new string('A', 43),
                Preset = RemotePresets.IspmanagerSites,
            },
        ],
        Archive = new ArchiveOptions { Format = format, Level = 1 },
        Destinations = [new TaskDestination { Kind = DestinationKinds.Local, Path = _temp.Combine("Backup") }],
        Verify = new VerifyOptions { EveryRuns = 1 },
        Vss = new VssOptions { Enabled = false },
    };

    private BackupResult Run(TaskDefinition task, DateTimeOffset when)
    {
        var engine = new BackupEngine(_platform, _store, _log);
        using var gate = new PauseGate();
        return engine.Run(new BackupRequest
        {
            Task = task,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual,
            StartedAt = when,
            TimeZone = TimeZoneInfo.Utc,
            RemoteRetryDelay = TimeSpan.Zero,
        }, gate, TestContext.Current.CancellationToken);
    }

    private List<StoredSet> Sets(TaskDefinition task)
    {
        string folder = _temp.Combine("Backup");
        return Directory.Exists(folder) ? [.. SetCatalog.Scan(folder, task.Id, new ArchiveAccess(_platform.Archives, null))] : [];
    }

    private string Restore(List<StoredSet> sets, string setName)
    {
        string target = _temp.Combine("Restored-" + Guid.NewGuid().ToString("N"));
        var result = new RestoreEngine(_log).Run(
            new RestoreRequest { Sets = sets, Set = sets.Single(s => s.Header.SetName == setName), TargetFolder = target, Existing = RestoreExisting.Overwrite, Access = new ArchiveAccess(_platform.Archives, null) },
            TestContext.Current.CancellationToken);
        Assert.True(result.Status == RunStatuses.Success, Log());
        return target;
    }

    /// <summary>The members of a tar: name → content (folders "", links "-> target").</summary>
    private static Dictionary<string, string> ReadTar(string path)
    {
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        using var stream = File.OpenRead(path);
        using var reader = new TarReader(stream);
        while (reader.GetNextEntry() is { } entry)
        {
            string content = entry.EntryType switch
            {
                TarEntryType.Directory => string.Empty,
                TarEntryType.SymbolicLink => "-> " + entry.LinkName,
                _ => entry.DataStream is null ? string.Empty : new StreamReader(entry.DataStream).ReadToEnd(),
            };
            Assert.False(members.ContainsKey(entry.Name.TrimEnd('/')), "twice in the tar: " + entry.Name);
            members[entry.Name.TrimEnd('/')] = content;
        }

        return members;
    }

    private static int IndexOf(byte[] bytes, byte[] part)
    {
        for (int i = 0; i + part.Length <= bytes.Length; i++)
        {
            if (bytes.AsSpan(i, part.Length).SequenceEqual(part))
            {
                return i;
            }
        }

        throw new InvalidOperationException("not found");
    }

    private string Log() => string.Join(Environment.NewLine, _log.Lines.Select(l => l.Message));
}
