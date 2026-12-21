using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Core.Remote;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

public sealed class SnapshotScopeReplayTests : IDisposable
{
    private static readonly DateTimeOffset Stamp = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);
    private static readonly string[] Roots = ["west/docs", "west-docs"];
    private static readonly string[] Masks = ["west/docs/cache*", "west-docs/private?.txt"];
    private static readonly string[] Members = ["west/docs/", "west/docs/data", "west-docs/", "west-docs/record"];
    private const string Capture = "2026-12-01T07:10:01.1000000+00:00/2026-12-01T07:10:01.8000000+00:00";
    private const string Dumps = "2026-12-01T07:10:02.5000000+00:00/2026-12-01T07:10:02.4000000+00:00";
    private readonly TempFolder _temp = new();
    private readonly ArchiveAccess _access = new(new TestPlatform().Archives, null);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void The_isolated_reader_checks_every_root_and_captures_the_selection_before_reading()
    {
        var tar = Tar([.. Members, "west-docs/child/", "west-docs/child/private1.txt"]);
        Assert.Equal(Hash(tar), Receive(tar), ignoreCase: true);
        Assert.Throws<InvalidDataException>(() => new SnapshotReceiver.Selection(["web", "web/tmp"], []));
        Assert.Throws<InvalidDataException>(() => new SnapshotReceiver.Selection(["web", "web"], []));
        Assert.Throws<InvalidDataException>(() => new SnapshotReceiver.Selection(["web"], ["sibling/*"]));
        Assert.Throws<InvalidDataException>(() => new SnapshotReceiver.Selection(["web"], ["web/../sibling"]));
        var selection = new SnapshotReceiver.Selection(["web"], ["web/?"]);
        Assert.True(selection.Excluded([.. "web/"u8, 255]));
        Assert.False(selection.Excluded("web/ф"u8));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public void Neither_the_receiver_nor_a_replay_accepts_raw_sqlite_members(string suffix)
    {
        const string database = "west/docs/books.db";
        string path = database + suffix;
        var tar = Tar([.. Members, path]);
        Assert.Throws<InvalidDataException>(() => Receive(tar, [database]));

        var set = Store(false, true, sqlite: true);
        var manifest = SetCatalog.ReadManifest(set, _access);
        manifest.Files.Add(manifest.Files[1] with { Path = "/" + path });
        Assert.Throws<InvalidDataException>(() => SnapshotReplay.ForStored(set.Header, manifest.Header, manifest.Files));
    }

    [Fact]
    public void SQLite_exclusions_are_literal_and_the_parent_must_be_a_real_directory()
    {
        const string database = "west/docs/app/books.db";
        var tar = Tar([.. Members, "west/docs/app/", database + "-wal.bak", database + ".old"]);
        Assert.Equal(Hash(tar), Receive(tar, [database]), ignoreCase: true);
        Assert.Throws<InvalidDataException>(() => Receive(Tar(Members), [database]));
        Assert.Throws<InvalidDataException>(() => Receive(Tar([.. Members, "west/docs/app"]), [database]));
        Assert.Throws<InvalidDataException>(() => Receive(tar, ["west/docs/cache/books.db"]));
        Assert.Throws<InvalidDataException>(() => Receive(tar, ["elsewhere/books.db"]));
        Assert.Throws<InvalidDataException>(() => Receive(tar, [database, database]));
        Assert.Throws<InvalidDataException>(() => Receive(tar, [database + "-WAL"]));
    }

    [Theory]
    [InlineData("/", "var")]
    [InlineData("/", "var/tmp")]
    [InlineData("/var", "tmp")]
    [InlineData("/VAR", "TMP")]
    public void Earlier_permissions_cannot_publish_the_helpers_private_database_folder(string mount, string root)
    {
        string hidden = root + (root == "var" ? "/tmp/" : "/") + "custos-helper-sqlite-v1";
        string[] dirs = root == "var" ? ["var/", "var/tmp/"] : [root + "/"];
        var tar = Tar([.. dirs, hidden + "/", hidden + "/copy"]);
        Assert.Throws<InvalidDataException>(() => Receive(tar, root: root, mount: mount));
        var ordinary = Tar([.. dirs, hidden + "-user/"]);
        Assert.Equal(Hash(ordinary), Receive(ordinary, root: root, mount: mount), ignoreCase: true);

        var header = new SetManifestHeader
        {
            SourceKind = SourceKinds.Ssh, BackupType = BackupTypes.Full,
            Remote = new ManifestRemote { SnapshotMount = mount, HelperVersion = "2.1", Roots = ["/" + root] },
        };
        var files = dirs.Append(hidden + "/").Select(path => new ManifestFile("/" + path.TrimEnd('/'), 0, Stamp.UtcDateTime, true, null)
        {
            Posix = new("d", "755", 0, 0, "test", "test", null, DateTime.UnixEpoch),
        }).ToList();
        Assert.Throws<InvalidDataException>(() => SnapshotReplay.ForStored(header, header, files));
    }

    [Fact]
    public void Private_work_exclusion_depends_on_the_approved_mount_not_just_the_relative_path()
    {
        const string privatePath = "var/tmp/custos-helper-sqlite-v1";
        Assert.Throws<InvalidDataException>(() => new SnapshotReceiver.Selection([privatePath], []));
        Assert.Throws<InvalidDataException>(() => new SnapshotReceiver.Selection(["custos-helper-sqlite-v1/sub"], [], mount: "/var/tmp"));
        var ordinary = new SnapshotReceiver.Selection(["var"], [], mount: "/srv");
        Assert.False(ordinary.Excluded(Encoding.UTF8.GetBytes(privatePath + "/report")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SQLite_restores_only_standalone_files_and_distinguishes_equal_basenames(bool zip)
    {
        var set = Store(zip, true, sqlite: true);
        var result = Restore(set);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.Equal(4, result.FilesRestored);
        Assert.Equal(2, Directory.GetFiles(_temp.Combine("restore", "db", "sqlite")).Length);
        Assert.Equal("db/sqlite/01-books.sqlite", set.Header.Databases[0].File);
        Assert.Equal("db/sqlite/02-books_2.sqlite", set.Header.Databases[1].File);
        foreach (var db in set.Header.Databases)
        {
            string path = Path.Combine(_temp.Combine("restore"), db.File!);
            Assert.Equal(db.Sha256, Hash(File.ReadAllBytes(path)));
        }
    }

    [Theory]
    [InlineData(false, "wal-mode")]
    [InlineData(true, "bad-pages")]
    [InlineData(true, "sql")]
    public void Even_a_matching_hash_cannot_authorize_an_invalid_sqlite_envelope(bool zip, string damage)
    {
        var set = Store(zip, true, damage, sqlite: true);
        string first = _temp.WriteFile("restore/west-docs.tar", "old", Stamp.UtcDateTime);
        var result = Restore(set);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(0, result.FilesRestored);
        Assert.Equal(first, Assert.Single(Directory.GetFiles(_temp.Combine("restore"), "*", SearchOption.AllDirectories)));
        Assert.Equal("old", File.ReadAllText(first));
    }

    [Theory]
    [InlineData("-wal", false)]
    [InlineData("-shm", false)]
    [InlineData("-journal", false)]
    [InlineData("-wal", true)]
    public void Old_or_concurrently_created_sidecars_block_publication_without_being_deleted(string suffix, bool late)
    {
        var set = Store(true, true, sqlite: true);
        string relative = "restore/" + set.Header.Databases[1].File;
        string old = _temp.WriteFile(relative, "previous database", Stamp.UtcDateTime);
        string journal = old + suffix;
        if (!late)
        {
            File.WriteAllText(journal, "old journal");
        }
        var result = Restore(set, progress: _ =>
        {
            if (late && !File.Exists(journal))
            {
                File.WriteAllText(journal, "old journal");
            }
        });
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(Messages.SnapshotSqliteSidecar, result.ErrorMessage);
        Assert.Equal(0, result.FilesRestored);
        Assert.Equal("previous database", File.ReadAllText(old));
        Assert.Equal("old journal", File.ReadAllText(journal));
        Assert.Equal(2, Directory.GetFiles(_temp.Combine("restore"), "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void A_dangling_sidecar_link_is_not_an_empty_destination()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var set = Store(false, true, sqlite: true);
        string journal = Path.Combine(_temp.Combine("restore"), set.Header.Databases[0].File!) + "-journal";
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        string target = _temp.Combine("missing");
        File.CreateSymbolicLink(journal, target);
        var result = Restore(set);
        Assert.Equal(Messages.SnapshotSqliteSidecar, result.ErrorMessage);
        Assert.Equal(0, result.FilesRestored);
        Assert.Equal(target, new FileInfo(journal).LinkTarget);
        Assert.False(File.Exists(target));
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void Local_database_publication_checks_for_sidecars_but_ordinary_files_are_still_restored(string format)
    {
        _ = DatabaseFile(false, null);
        string[] names = ["plain.sqlite", "plain.sqlite-wal", "plain.sqlite-shm", "plain.sqlite-journal"];
        foreach (string name in names)
        {
            _temp.WriteFile("docs/" + name, name, Stamp.UtcDateTime);
        }
        var task = new TaskDefinition
        {
            Name = "Books", BackupType = BackupTypes.Full, Vss = new() { Enabled = false }, Archive = new() { Format = format },
            Sources = [new TaskSource { Path = _temp.Combine("docs") }],
            Destinations = [new TaskDestination { Path = _temp.Combine("sets") }],
            DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = _temp.Combine("example1.db") }],
        };
        using var gate = new PauseGate();
        var result = new BackupEngine(new TestPlatform(), new MemoryFileStateStore(), new TestLog()).Run(new BackupRequest
        {
            Task = task, RunId = Guid.NewGuid().ToString(), Trigger = RunTriggers.Manual, StartedAt = Stamp, TimeZone = TimeZoneInfo.Utc,
        }, gate, Token);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        var set = Assert.Single(SetCatalog.Scan(_temp.Combine("sets"), task.Id, _access));
        var dump = Assert.Single(set.Header.Databases);
        string old = _temp.WriteFile("restore/" + dump.File, "old database", Stamp.UtcDateTime);
        var journal = _temp.WriteFile("restore/" + dump.File + "-wal", "old journal", Stamp.UtcDateTime);
        _temp.WriteFile("restore/docs/plain.sqlite-wal", "old file", Stamp.UtcDateTime);

        var blocked = Restore(set);
        Assert.Equal(RunStatuses.Error, blocked.Status);
        Assert.Equal(1, blocked.FilesFailed);
        Assert.Contains(Messages.SnapshotSqliteSidecar, blocked.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("old database", File.ReadAllText(old));
        Assert.Equal("old journal", File.ReadAllText(journal));
        foreach (string name in names)
        {
            Assert.Equal(name, File.ReadAllText(_temp.Combine("restore", "docs", name)));
        }
        var clean = new RestoreEngine(new TestLog()).Run(new RestoreRequest
        {
            Sets = [set], Set = set, Access = _access, TargetFolder = _temp.Combine("restore"),
            DumpsFolder = _temp.Combine("clean"), Existing = RestoreExisting.Overwrite,
        }, Token);
        Assert.True(clean.Status == RunStatuses.Success, clean.ErrorMessage);
        Assert.Equal(dump.Sha256, Hash(File.ReadAllBytes(Path.Combine(_temp.Combine("clean"), dump.File!))));
    }

    [Fact]
    public void SQLite_cannot_change_its_capture_interval_version_mount_or_selected_paths()
    {
        var set = Store(false, true, sqlite: true);
        Reject(h => h.Remote!.DatabaseWindow = Dumps);
        Reject(h => h.Remote!.HelperVersion = "2.2");
        Reject(h => h.Remote!.SnapshotMount = "/other");
        Reject(h => h.Remote!.SnapshotExcludes = ["west/docs/*.db"]);
        Reject(h => h.Databases[0].Name = "/srv/elsewhere/books.db");
        Reject(h => h.Databases[0].Name = "/srv/west/docs/books.db-wal");
        Reject(h => h.Databases[0].Engine = DbEngines.MySql);
        Reject(h => h.Databases[0].File = "db/sqlite/books.db");
        Reject(h => h.Databases[0].Bytes = 99);
        Reject(h => h.Databases[0].Bytes = SnapshotDatabaseClient.MaxSqliteBytes + 512);
        Reject(h => h.Remote = null);

        var rootMount = SetCatalog.ReadManifest(set, _access);
        rootMount.Header.Remote!.SnapshotMount = "/";
        foreach (var db in rootMount.Header.Databases)
        {
            db.Name = db.Name!["/srv".Length..];
        }
        Assert.NotNull(SnapshotReplay.ForStored(rootMount.Header, rootMount.Header, rootMount.Files));

        void Reject(Action<SetManifestHeader> change)
        {
            var manifest = SetCatalog.ReadManifest(set, _access);
            change(manifest.Header);
            Assert.Throws<InvalidDataException>(() => SnapshotReplay.ForStored(manifest.Header, manifest.Header, manifest.Files));
        }
    }

    [Theory]
    [InlineData("west/docs/")]
    [InlineData("west/docs/,west-docs")]
    [InlineData("west/docs/,west-docs/,other/")]
    [InlineData("west/docs/,west-docs/,west/docs/")]
    [InlineData("west/docs/,west-docs/,west-docs-a/file")]
    [InlineData("west/docs/,west-docs/,west-docs/missing/file")]
    [InlineData("west/docs/,west-docs/,west/docs/../")]
    [InlineData("west/docs/,west-docs/,west/docs/tmp,west/docs/tmp/other")]
    [InlineData("west/docs/,west-docs/,west/docs/cache1/")]
    [InlineData("west/docs/,west-docs/,west-docs/private1.txt")]
    public void Even_a_correct_frame_hash_does_not_authorize_an_incomplete_or_expanded_selection(string members)
    {
        var tar = Tar(members.Split(','));
        Assert.Throws<InvalidDataException>(() => Receive(tar));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Restore_splits_by_root_and_preserves_distinct_colliding_names(bool zip, bool withDatabases)
    {
        var set = Store(zip, withDatabases);
        Assert.Equal(Masks, set.Header.Remote!.SnapshotExcludes);
        Assert.Equal(withDatabases ? 2 : 0, set.Header.Remote.SnapshotDatabaseCount);
        var result = Restore(set);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.Equal(withDatabases ? 4 : 2, result.FilesRestored);
        var contents = Directory.GetFiles(_temp.Combine("restore"), "*.tar").Select(TarContents).ToArray();
        Assert.Equal(2, contents.Length);
        Assert.Contains("west/docs,west/docs/data", contents);
        Assert.Contains("west-docs,west-docs/record", contents);
        foreach (var db in set.Header.Databases)
        {
            string path = Path.Combine(_temp.Combine("restore"), db.File!);
            Assert.Equal(db.Sha256, Hash(File.ReadAllBytes(path)));
        }
    }

    [Theory]
    [InlineData(false, "truncated")]
    [InlineData(true, "truncated")]
    [InlineData(false, "wrong-hash")]
    [InlineData(true, "wrong-hash")]
    [InlineData(false, "missing")]
    [InlineData(true, "missing")]
    [InlineData(true, "duplicate")]
    public void An_invalid_second_dump_never_publishes_any_archive_or_dump(bool zip, string damage)
    {
        var set = Store(zip, true, damage);
        string previous = _temp.WriteFile("restore/west-docs.tar", "old", Stamp.UtcDateTime);
        var result = Restore(set);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(0, result.FilesRestored);
        Assert.Equal(0, result.Bytes);
        Assert.Equal(previous, Assert.Single(Directory.GetFiles(_temp.Combine("restore"), "*", SearchOption.AllDirectories)));
        Assert.Equal("old", File.ReadAllText(previous));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void Snapshot_restore_applies_the_set_date_to_each_tar_even_when_root_names_collide(bool zip, int days)
    {
        var set = Store(zip, databases: true);
        DateTime date = set.Header.StartedAt.UtcDateTime;
        string first = _temp.WriteFile("restore/west-docs.tar", "old", date.AddDays(-1));
        string second = _temp.WriteFile("restore/west-docs-2.tar", "keep", date.AddDays(days));
        string readme = _temp.WriteFile("restore/README.txt", "local notes\r\n", date.AddDays(-1));
        byte[] notes = File.ReadAllBytes(readme);

        var skip = Restore(set, RestoreExisting.Skip);
        Assert.Equal(RunStatuses.Success, skip.Status);
        Assert.Equal(2, skip.FilesSkipped);
        Assert.Equal(2, skip.FilesRestored); // Only the two SQL files were missing.
        Assert.Equal("old", File.ReadAllText(first));
        Assert.Equal("keep", File.ReadAllText(second));
        Assert.Equal(notes, File.ReadAllBytes(readme));

        File.SetLastWriteTimeUtc(readme, date.AddDays(days));
        var older = Restore(set, RestoreExisting.OverwriteOlder);
        Assert.Equal(RunStatuses.Success, older.Status);
        Assert.Equal(3, older.FilesSkipped); // Both dumps already have the set time.
        Assert.Equal(1, older.FilesRestored);
        Assert.Equal("west/docs,west/docs/data", TarContents(first));
        Assert.Equal("keep", File.ReadAllText(second));
        Assert.Equal(date.AddDays(days), File.GetLastWriteTimeUtc(second));
        Assert.Equal(notes, File.ReadAllBytes(readme));

        File.Delete(readme);
        File.Delete(first);
        Assert.Equal(RunStatuses.Success, Restore(set, RestoreExisting.Skip).Status);
        string guide = File.ReadAllText(readme);
        Assert.Contains("/srv/west/docs → west-docs.tar", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("west-docs-2.tar", guide, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.SnapshotReadmeSql, guide, StringComparison.Ordinal);

        var overwrite = Restore(set, RestoreExisting.Overwrite);
        Assert.Equal(RunStatuses.Success, overwrite.Status);
        Assert.Equal(0, overwrite.FilesSkipped);
        Assert.Equal(4, overwrite.FilesRestored);
        Assert.Equal("west-docs,west-docs/record", TarContents(second));
        Assert.Contains("/srv/west/docs", File.ReadAllText(readme), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RestoreExisting.Skip)]
    [InlineData(RestoreExisting.OverwriteOlder)]
    public void Skipping_an_existing_tar_does_not_skip_integrity_checks_or_replace_its_data(RestoreExisting existing)
    {
        var set = Store(false, true, "wrong-hash");
        string first = _temp.WriteFile("restore/west-docs.tar", "old1", Stamp.UtcDateTime);
        string second = _temp.WriteFile("restore/west-docs-2.tar", "old2", Stamp.UtcDateTime);
        var result = Restore(set, existing);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(0, result.FilesRestored);
        Assert.Equal(2, result.FilesSkipped);
        Assert.Equal("old1", File.ReadAllText(first));
        Assert.Equal("old2", File.ReadAllText(second));
    }

    [Fact]
    public void Losing_the_source_kind_is_not_a_downgrade_to_ordinary_restore()
    {
        var set = Store(false, true);
        set.Header.SourceKind = null;
        Assert.True(RestoreEngine.IsRemote(set.Header));
        Assert.Throws<InvalidDataException>(() => Restore(set));
        Assert.False(Directory.Exists(_temp.Combine("restore")));
    }

    [Fact]
    public void A_symlink_at_the_dump_folder_does_not_redirect_the_restore()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var set = Store(true, true);
        Directory.CreateDirectory(_temp.Combine("restore"));
        string other = Directory.CreateDirectory(_temp.Combine("other")).FullName;
        Directory.CreateSymbolicLink(_temp.Combine("restore", "db"), other);
        var result = Restore(set);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(0, result.FilesRestored);
        Assert.Empty(Directory.GetFileSystemEntries(other));
        Assert.Empty(Directory.GetFiles(_temp.Combine("restore")));
    }

    [Fact]
    public void Replacing_the_rules_or_a_dump_after_cataloguing_is_rejected_before_publication()
    {
        var set = Store(false, true);
        Reject(h => h.Remote!.Roots.Reverse());
        Reject(h => h.Remote!.SnapshotExcludes = null);
        Reject(h => h.Remote!.SnapshotExcludes!.Clear());
        Reject(h => h.Remote!.SnapshotDatabaseCount = null);
        Reject(h => h.Remote!.SnapshotDatabaseCount = 1);
        Reject(h => h.Remote!.DatabaseWindow = null);
        Reject(h => h.Remote!.DatabaseWindow = Capture);
        Reject(h => h.Remote!.SnapshotWindow = "invalid");
        Reject(h => h.Remote!.HelperVersion = "2.1");
        Reject(h => h.Databases.RemoveAt(0));
        Reject(h => h.Databases[0].File = "../other");
        Reject(h => h.Databases[0].Name = null);
        Reject(h => h.Databases[0].Ok = false);
        Reject(h => h.Databases[0].Sha256 = new string('0', 64));
        Reject(h => h.Databases[0].Engine = "mysql");
        Reject(h => h.Databases[0].Name = "postgres");
        Reject(h => h.Databases[0].Server = "elsewhere");
        Reject(h => h.Databases[0].Name = h.Databases[1].Name);
        Reject(h => h.Remote!.SnapshotExcludes = ["west/docs/data"]);
        Reject(h => h.Databases[0].File = "db/postgresql/sibling.sql");

        void Reject(Action<SetManifestHeader> change)
        {
            var manifest = SetCatalog.ReadManifest(set, _access);
            change(manifest.Header);
            Assert.Throws<InvalidDataException>(() => SnapshotReplay.ForStored(set.Header, manifest.Header, manifest.Files));
        }
    }

    [Fact]
    public void Even_before_cataloguing_a_malformed_selection_must_not_look_like_a_v1_backup()
    {
        var set = Store(true, true);
        Reject(h => h.Remote!.SnapshotWindow = null);
        Reject(h => h.Remote!.DatabaseWindow = Dumps.Replace("+00:00", "+02:00", StringComparison.Ordinal));
        Reject(h => h.Remote!.SnapshotExcludes = null);
        Reject(h => h.Remote!.SnapshotDatabaseCount = 0);
        Reject(h => h.Remote!.SnapshotExcludes = ["west/docs/data"]);
        Reject(h => h.Remote!.SnapshotExcludes = ["other/*"]);
        Reject(h => h.Remote!.Roots = ["/west", "/west/docs"]);
        Reject(h => h.Databases[0].Name = "template1");
        Reject(h => h.Databases[0].File = "../name.sql");
        Reject(h => h.Databases[0].File = "db/postgresql/other.sql");
        Reject(h => h.Databases[1].Name = h.Databases[0].Name);
        Reject(h => h.Databases[1].Ok = false);
        Reject(h => h.Databases[1].Bytes = 0);
        Reject(h => h.Databases[1].Bytes = long.MaxValue);
        Reject(h => h.Databases[1].Sha256 = new string('z', 64));

        void Reject(Action<SetManifestHeader> change)
        {
            var manifest = SetCatalog.ReadManifest(set, _access);
            change(manifest.Header);
            Assert.Throws<InvalidDataException>(() => SnapshotReplay.ForStored(manifest.Header, manifest.Header, manifest.Files));
        }
    }

    private static string? Receive(byte[] tar, string[]? sqlite = null, string? root = null, string mount = "/")
    {
        string id = Guid.NewGuid().ToString("N");
        using var peer = new SnapshotSessionTests.Peer { Bytes = SnapshotSessionTests.FrameTar(id, tar) };
        using var stream = new RemoteStream(peer.Start(SnapshotWire.Command, Token), 1_000_000);
        string[] roots = root is null ? [.. Roots] : [root];
        string[] excludes = root is null ? [.. Masks] : [];
        using var reader = new SnapshotReceiver.Reader(stream, roots, excludes, SnapshotWire.BoundHash(id, SnapshotSessionTests.TestPolicy),
            tar.Length, null, Token, sqlite, mount);
        roots[0] = "other";
        if (excludes.Length > 0)
        {
            excludes[0] = "west/docs/*";
        }
        if (sqlite is { Length: > 0 })
        {
            sqlite[0] = "west/docs/mutated.db";
        }
        var buffer = new byte[101];
        while (reader.Read(buffer) != 0) { }
        return reader.Digest;
    }

    private static string TarContents(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new TarReader(stream);
        var names = new List<string>();
        while (reader.GetNextEntry() is { } entry)
        {
            names.Add(entry.Name.TrimEnd('/'));
        }
        return string.Join(',', names);
    }

    private static string Hash(byte[] bytes) => SetManifest.ToHex(SHA256.HashData(bytes));

    private static byte[] Tar(string[] members)
    {
        using var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (string name in members)
            {
                bool folder = name.EndsWith('/');
                var entry = new UstarTarEntry(folder ? TarEntryType.Directory : TarEntryType.RegularFile, name)
                {
                    Mode = (UnixFileMode)(folder ? 493 : 420), ModificationTime = Stamp, UserName = "test", GroupName = "test",
                };
                using var data = new MemoryStream("marker"u8.ToArray());
                if (!folder)
                {
                    entry.DataStream = data;
                }
                writer.WriteEntry(entry);
            }
        }
        return stream.ToArray();
    }

    private RestoreResult Restore(StoredSet set, RestoreExisting existing = RestoreExisting.Overwrite,
        Action<RestoreProgress>? progress = null) => new RestoreEngine(new TestLog(), progress).Run(new RestoreRequest
    {
        Sets = [set], Set = set, Access = _access, TargetFolder = _temp.Combine("restore"), Existing = existing,
    }, Token);

    private StoredSet Store(bool zip, bool databases, string? damage = null, bool sqlite = false)
    {
        byte[] tar = Tar(Members);
        var header = new SetManifestHeader
        {
            TaskId = "task", RunId = "run", SetName = "copy", BackupType = BackupTypes.Full, Status = RunStatuses.Success,
            StartedAt = Stamp, FinishedAt = Stamp, SourceKind = SourceKinds.Ssh, FileCount = 2, SetFileCount = 2, SetBytes = 12,
            Remote = new ManifestRemote
            {
                Host = "local", HelperVersion = sqlite ? "2.3" : "2.2", SnapshotMount = "/srv", SnapshotTarSha256 = Hash(tar), SnapshotMethod = "lvm",
                Roots = [.. Roots.Select(name => "/" + name)], SnapshotExcludes = [.. Masks], SnapshotDatabaseCount = databases ? 2 : 0,
                SnapshotWindow = databases ? Capture : null, DatabaseWindow = sqlite ? Capture : databases ? Dumps : null,
            },
        };
        var files = new List<ManifestFile>();
        foreach (string path in Members)
        {
            bool folder = path.EndsWith('/');
            files.Add(new("/" + path.TrimEnd('/'), folder ? 0 : 6, Stamp.UtcDateTime, true, folder ? null : Hash("marker"u8.ToArray()))
            {
                Posix = new(folder ? "d" : "f", folder ? "755" : "644", 0, 0, "test", "test", null, DateTime.UnixEpoch),
            });
        }
        var contents = new List<(string Path, byte[] Data)> { (BackupEngine.RemoteTarName, tar) };
        if (databases)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { DbTools.UsersFileStem };
            string engine = sqlite ? DbEngines.Sqlite : DbEngines.PostgreSql;
            string[] names = sqlite ? ["/srv/west/docs/books.db", "/srv/west-docs/books.sqlite3"] : ["Офис", "База"];
            foreach (string name in names)
            {
                string path = SnapshotDatabaseClient.SetPath(engine, name, used);
                bool second = name == names[1];
                byte[] data = sqlite ? DatabaseFile(second, damage)
                    : Encoding.UTF8.GetBytes($"-- {name}\n" + (second && damage == "truncated" ? "" : "-- PostgreSQL database dump complete\n--\n"));
                header.Databases.Add(new ManifestDatabase
                {
                    Engine = engine, Name = name, File = path, Server = "local", Bytes = data.Length, Ok = true, Sha256 = Hash(data),
                });
                if (second && damage == "missing")
                {
                    continue;
                }
                if (second && damage == "wrong-hash")
                {
                    data[0] ^= 1;
                }
                contents.Add((path, data));
                if (second && damage == "duplicate")
                {
                    contents.Add((path, data));
                }
            }
        }
        using var manifest = new MemoryStream();
        SetManifest.Write(manifest, header, files);
        contents.Add((SetManifest.FileName, manifest.ToArray()));
        string root = Directory.CreateDirectory(_temp.Combine("sets")).FullName;
        if (zip)
        {
            using var archive = ZipFile.Open(Path.Combine(root, "copy.zip"), ZipArchiveMode.Create);
            foreach (var (path, data) in contents)
            {
                using var stream = archive.CreateEntry(path).Open();
                stream.Write(data);
            }
        }
        else
        {
            foreach (var (path, data) in contents)
            {
                string file = Path.Combine(root, "copy", path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
            }
        }
        return Assert.Single(SetCatalog.Scan(root, header.TaskId, _access));
    }

    // Generate our own synthetic input. Restored data is only compared byte-for-byte.
    private byte[] DatabaseFile(bool second, string? damage)
    {
        string path = _temp.Combine(second ? "example2.db" : "example1.db");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE; CREATE TABLE items(id INTEGER); INSERT INTO items VALUES($id)";
            command.Parameters.AddWithValue("$id", second ? 2 : 1);
            command.ExecuteNonQuery();
        }
        byte[] data = File.ReadAllBytes(path);
        if (second)
        {
            switch (damage)
            {
                case "wal-mode": data[18] = data[19] = 2; break;
                case "bad-pages": data.AsSpan(28, 4).Clear(); break;
                case "sql": data[0] = (byte)'-'; break;
            }
        }
        return data;
    }
}
