using System.Security.Cryptography;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

public sealed class RecoveryPublicationTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Modified = Start.AddDays(-1).UtcDateTime;
    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private readonly MemoryFileStateStore _store = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Each_destination_gets_the_exact_published_manifest(string format)
    {
        var task = NewTask(format);
        task.Destinations.Add(new TaskDestination { Path = _temp.Combine("Second") });
        task.Layout.NameTemplate = "Copy";
        Directory.CreateDirectory(_temp.Combine("First", "Copy"));
        task.Verify.EveryRuns = 1;

        var result = Run(task);

        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Empty(result.ApplicationManifests);
        Assert.Equal(2, result.RecoveryReceipts.Count);
        var access = new ArchiveAccess(_platform.Archives, null);
        foreach (var destination in task.Destinations)
        {
            var set = Assert.Single(SetCatalog.Scan(destination.Path, task.Id, access));
            var receipt = Assert.Single(result.RecoveryReceipts, item => item.DestinationId == destination.Id);
            Assert.Equal(new RecoveryReceipt(task.Id, "first", destination.Id, set.Header.SetName,
                format == ArchiveFormats.None ? "folder" : format, Digest(ManifestBytes(set, access)), null), receipt);
            Assert.Single(RecoveryCheck.Read([set], access, new RecoveryBundle(1, [receipt]), TestContext.Current.CancellationToken));
        }
        // A folder name is chosen per destination, while archive bytes are shared across all outputs.
        Assert.Equal(format == ArchiveFormats.None ? 2 : 1,
            result.RecoveryReceipts.Select(r => r.ManifestSha256).Distinct().Count());
    }

    [Theory]
    [InlineData(TestDestinations.GDrive, ArchiveFormats.None)]
    [InlineData(TestDestinations.Dropbox, ArchiveFormats.Zip)]
    public void Remote_manifests_verify_with_a_receipt_retained_locally(string kind, string format)
    {
        var task = NewTask(format);
        var destination = TestDestinations.Create(kind, _platform, _temp);
        task.Destinations = [destination];

        var result = Run(task);

        Assert.Equal(RunStatuses.Success, result.Status);
        var receipt = Assert.Single(result.RecoveryReceipts);
        using var store = _platform.OpenStore(destination);
        var access = new ArchiveAccess(_platform.Archives, null, store);
        var set = Assert.Single(SetCatalog.Scan(store, store.Root, task.Id, access));
        Assert.Single(RecoveryCheck.Read([set], access, new RecoveryBundle(1, [receipt]), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(BackupTypes.Incremental, "second")]
    [InlineData(BackupTypes.Differential, "first")]
    public void Receipts_reference_the_exact_predecessor_and_cover_inherited_files(string type, string parent)
    {
        var task = NewTask();
        task.BackupType = type;
        var full = Assert.Single(Run(task).RecoveryReceipts);
        Assert.Null(full.PreviousRunId);
        var quiet = Run(task, "quiet", 1);
        Assert.True(quiet.NothingToDo);
        Assert.Empty(quiet.RecoveryReceipts);

        _temp.WriteFile("alpha/changed.txt", "second", Modified);
        var second = Assert.Single(Run(task, "second", 2).RecoveryReceipts);
        Assert.Equal("first", second.PreviousRunId);
        _temp.WriteFile("alpha/changed.txt", "third", Modified.AddHours(1));
        var third = Assert.Single(Run(task, "third", 3).RecoveryReceipts);
        Assert.Equal(parent, third.PreviousRunId);
        var sets = SetCatalog.Scan(task.Destinations[0].Path, task.Id);
        var bundle = new RecoveryBundle(1, type == BackupTypes.Incremental ? [full, second, third] : [full, third]);
        var chain = bundle.Sets.Select(item => sets.Single(set => set.Header.RunId == item.RunId)).ToList();
        var verified = RecoveryCheck.Read(chain, new ArchiveAccess(_platform.Archives, null), bundle, TestContext.Current.CancellationToken);
        var inherited = Assert.Single(verified[^1].Files, f => !f.InSet);
        Assert.NotNull(inherited.Sha256);
    }

    [Fact]
    public void A_7z_manifest_written_before_the_source_digest_keeps_the_ordinary_backup_only()
    {
        var task = NewTask(ArchiveFormats.SevenZip, "zulu");
        var result = Run(task);

        Assert.Equal(RunStatuses.Success, result.Status);
        var access = new ArchiveAccess(_platform.Archives, null);
        var set = Assert.Single(SetCatalog.Scan(task.Destinations[0].Path, task.Id, access));
        Assert.Null(Assert.Single(SetCatalog.ReadManifest(set, access).Files).Sha256);
        Assert.Empty(result.RecoveryReceipts);
    }

#if !CUSTOS_LEGACY
    [Fact]
    public void A_staged_sqlite_dump_already_has_complete_coverage_in_an_early_7z_manifest()
    {
        var task = NewTask(ArchiveFormats.SevenZip);
        task.Sources.Clear();
        string path = _temp.Combine("shop.db");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE orders(id INTEGER); INSERT INTO orders VALUES(1);";
            command.ExecuteNonQuery();
        }
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = path }];

        var result = Run(task);

        Assert.Equal(RunStatuses.Success, result.Status);
        var receipt = Assert.Single(result.RecoveryReceipts);
        var access = new ArchiveAccess(_platform.Archives, null);
        var set = Assert.Single(SetCatalog.Scan(task.Destinations[0].Path, task.Id, access));
        var dump = Assert.Single(set.Header.Databases);
        Assert.Equal(1, set.Header.FileCount);
        Assert.Equal(0, set.Header.SetFileCount);
        Assert.Equal(dump.Bytes, set.Header.SetBytes);
        Assert.Equal(Digest(ManifestBytes(set, access)), receipt.ManifestSha256);
        Assert.Single(RecoveryCheck.Read([set], access, new RecoveryBundle(1, [receipt]), TestContext.Current.CancellationToken));
    }
#endif

    [Theory]
    [InlineData(ArchiveFormats.None, false)]
    [InlineData(ArchiveFormats.Zip, false)]
    [InlineData(ArchiveFormats.SevenZip, false)]
    [InlineData(ArchiveFormats.None, true)]
    [InlineData(ArchiveFormats.Zip, true)]
    public void Mixed_sets_require_every_dump_to_have_a_successful_outcome_and_digest_in_the_manifest(string format, bool broken)
    {
        var task = NewTask(format);
        var mysql = new FakeDbClient(DbEngines.MySql);
        mysql.Databases.Add("shop");
        if (broken)
        {
            mysql.Broken.Add("shop");
        }
        _platform.DbClients = (_, _) => mysql;
        _platform.DbAccounts["account"] = new DbAccount("test", "example");
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.MySql, BinDir = _temp.Path, CredentialId = "account" }];

        var result = Run(task);

        Assert.Equal(broken ? RunStatuses.Error : RunStatuses.Success, result.Status);
        Assert.NotEmpty(result.Databases);
        var access = new ArchiveAccess(_platform.Archives, null);
        var set = Assert.Single(SetCatalog.Scan(task.Destinations[0].Path, task.Id, access));
        if (broken || format == ArchiveFormats.SevenZip)
        {
            Assert.Contains(set.Header.Databases, d => d.Ok != true);
            Assert.Empty(result.RecoveryReceipts);
            return;
        }
        var receipt = Assert.Single(result.RecoveryReceipts);
        Assert.Equal(Digest(ManifestBytes(set, access)), receipt.ManifestSha256);
        Assert.Single(RecoveryCheck.Read([set], access, new RecoveryBundle(1, [receipt]), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_destination_cannot_replace_the_digest_by_editing_the_just_written_manifest()
    {
        var task = NewTask();
        byte[]? original = null;
        OnManifestCommitted(folder =>
        {
            string path = Path.Combine(folder, SetManifest.FileName);
            original = File.ReadAllBytes(path);
            File.AppendAllText(path, "\n");
        });

        var receipt = Assert.Single(Run(task).RecoveryReceipts);

        Assert.NotNull(original);
        Assert.Equal(Digest(original), receipt.ManifestSha256);
        string manifest = Path.Combine(task.Destinations[0].Path, receipt.SetName, SetManifest.FileName);
        Assert.NotEqual(Digest(File.ReadAllBytes(manifest)), receipt.ManifestSha256);
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void A_failed_final_rename_cannot_issue_a_receipt_or_suppress_the_other_destination(string format)
    {
        var task = NewTask(format);
        string blocked = _temp.Combine("Blocked");
        task.Destinations.Add(new TaskDestination { Path = blocked });
        _platform.FolderRenames = true;
        _platform.WrapStore = store => store.Root != blocked ? store : new GuardedStore(store)
        {
            Writing = path =>
            {
                if (Path.GetFileName(path) == SetManifest.FileName)
                {
                    string partial = Path.GetDirectoryName(path)!;
                    Assert.EndsWith(SetCatalog.PartialSuffix, partial, StringComparison.Ordinal);
                    Directory.CreateDirectory(partial[..^SetCatalog.PartialSuffix.Length]);
                }
                else if (path.EndsWith(".zip", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(path);
                }
            },
        };

        var result = Run(task);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(task.Destinations[0].Id, Assert.Single(result.RecoveryReceipts).DestinationId);
        Assert.Equal(RunStatuses.Error, Assert.Single(result.Destinations, d => d.DestinationId == task.Destinations[1].Id).Status);
    }

    [Theory]
    [InlineData(ArchiveFormats.None)]
    [InlineData(ArchiveFormats.Zip)]
    public void Retrying_an_interrupted_second_destination_keeps_each_receipt_chain_restorable(string format)
    {
        var task = NewTask(format);
        task.BackupType = BackupTypes.Incremental;
        var first = task.Destinations[0];
        var second = new TaskDestination { Path = _temp.Combine("Second") };
        task.Destinations.Add(second);
        _temp.WriteFile("alpha/unchanged.txt", "inherited", Modified);
        var full = Run(task);
        Assert.Equal(RunStatuses.Success, full.Status);

        // The size and timestamp alone cannot distinguish the two versions.
        _temp.WriteFile("alpha/a.txt", "later", Modified);
        _platform.WrapStore = store => store.Root != second.Path ? store : new GuardedStore(store)
        {
            Writing = path =>
            {
                if (Path.GetFileName(path) == SetManifest.FileName || path.EndsWith(".zip", StringComparison.Ordinal))
                {
                    throw new IOException("Second destination interrupted.");
                }
            },
        };
        var interrupted = Run(task, "interrupted", 24);
        Assert.Equal(RunStatuses.Error, interrupted.Status);
        var saved = Assert.Single(interrupted.RecoveryReceipts);
        Assert.Equal(first.Id, saved.DestinationId);
        Assert.Equal("interrupted", saved.RunId);
        _platform.WrapStore = null;
        var retry = Run(task, "retry", 25);
        Assert.Equal(RunStatuses.Success, retry.Status);
        Assert.Equal(BackupTypes.Incremental, retry.BackupType);
        Assert.Equal(2, retry.RecoveryReceipts.Count);

        // Move both media away from the configured paths. Neither export can depend on the other one.
        using var receiver = new TempFolder(physicalRoot: true);
        Directory.Move(_temp.Combine("alpha"), _temp.Combine("Offline"));
        foreach (var destination in task.Destinations)
        {
            Directory.Move(destination.Path, receiver.Combine(destination.Id));
        }
        var access = new ArchiveAccess(_platform.Archives, null);
        var token = TestContext.Current.CancellationToken;
        foreach (var destination in task.Destinations)
        {
            var sets = SetCatalog.Scan(receiver.Combine(destination.Id), null, access);
            Assert.Equal(destination == first ? 3 : 2, sets.Count);
            var parent = Assert.Single(full.RecoveryReceipts, item => item.DestinationId == destination.Id);
            Assert.Equal("first", parent.RunId);
            var retried = Assert.Single(retry.RecoveryReceipts, item => item.DestinationId == destination.Id);
            Assert.Equal("retry", retried.RunId);
            RecoveryReceipt[] children = destination == first ? [saved, retried] : [retried];
            foreach (var item in children)
            {
                Assert.Equal(parent.RunId, item.PreviousRunId);
                var set = Assert.Single(sets, set => set.Header.RunId == item.RunId);
                Assert.Equal(1, set.Header.SetFileCount);
                var target = Directory.CreateDirectory(receiver.Combine(destination.Id + "-" + item.RunId)).FullName;
                var request = new RestoreRequest
                {
                    Sets = sets, Set = set, TargetFolder = target, Access = access,
                    Receipt = RecoveryFile.Read(RecoveryFile.Write(new RecoveryBundle(1, [parent, item]))),
                };
                var engine = new RestoreEngine(new TestLog());
                Assert.True(engine.Preview(request, token).ManifestVerified);
                Assert.Empty(Directory.GetFileSystemEntries(target));
                Assert.Equal(RunStatuses.Success, engine.Run(request, token).Status);
                Assert.Equal("later", File.ReadAllText(Path.Combine(target, "alpha", "a.txt")));
                Assert.Equal("inherited", File.ReadAllText(Path.Combine(target, "alpha", "unchanged.txt")));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_cancelled_or_failed_stored_check_withholds_the_receipt_even_after_publication(bool cancel)
    {
        var task = NewTask();
        task.Verify.StoredEveryDays = 1;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        OnManifestCommitted(folder =>
        {
            if (cancel)
            {
                cancellation.Cancel();
            }
            else
            {
                File.AppendAllText(Path.Combine(folder, "alpha", "a.txt"), "changed");
            }
        });

        var result = Run(task, cancellation: cancellation.Token);

        Assert.Equal(cancel ? RunStatuses.Aborted : RunStatuses.Error, result.Status);
        Assert.Single(SetCatalog.Scan(task.Destinations[0].Path, task.Id));
        Assert.Empty(result.RecoveryReceipts);
        if (!cancel)
        {
            Assert.False(Assert.Single(result.Verify.Checks).Ok);
        }
    }

    [Theory]
    [InlineData(BackupTypes.Mirror)]
    [InlineData(BackupTypes.Full)]
    public void In_place_copies_never_receive_portable_receipts(string type)
    {
        var task = NewTask();
        task.BackupType = type;
        task.Layout.SeparateFolders = false;
        var result = Run(task);
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Empty(result.RecoveryReceipts);
    }

    [Fact]
    public void Losing_the_source_mount_during_final_checks_withholds_the_receipt()
    {
        var task = NewTask();
        bool lost = false;
        _platform.SourceVolumes = path => lost ? [] : [new SourceMount(path, "docs")];
        OnManifestCommitted(_ => lost = true);

        var result = Run(task);

        Assert.True(lost);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(result.RecoveryReceipts);
    }

    [Fact]
    public void A_nonportable_identifier_does_not_break_a_normal_backup()
    {
        var result = Run(NewTask(), "legacy.id");
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Empty(result.RecoveryReceipts);
    }

    [Fact]
    public void A_permissions_warning_does_not_invalidate_fully_covered_file_contents()
    {
        var task = NewTask();
        _platform.SecurityBroken = true;
        var result = Run(task);
        Assert.Equal(RunStatuses.Warning, result.Status);
        var receipt = Assert.Single(result.RecoveryReceipts);
        var set = Assert.Single(SetCatalog.Scan(task.Destinations[0].Path, task.Id));
        Assert.Single(RecoveryCheck.Read([set], new ArchiveAccess(_platform.Archives, null),
            new RecoveryBundle(1, [receipt]), TestContext.Current.CancellationToken));
    }

    private TaskDefinition NewTask(string format = ArchiveFormats.None, string source = "alpha")
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        _temp.WriteFile(source + "/a.txt", "first", Modified);
        return new TaskDefinition
        {
            Name = "Docs",
            BackupType = BackupTypes.Full,
            Sources = [new TaskSource { Path = _temp.Combine(source) }],
            Destinations = [new TaskDestination { Path = _temp.Combine("First") }],
            Vss = new VssOptions { Enabled = false },
            Archive = new ArchiveOptions { Format = format, Level = 0 },
            Copy = new CopyOptions { ReadRetries = 0 },
        };
    }

    private void OnManifestCommitted(Action<string> action)
    {
        _platform.WrapStore = store => new GuardedStore(store)
        {
            Refuse = path =>
            {
                if (Path.GetFileName(path) == UnfinishedMarker.FileName)
                {
                    action(Path.GetDirectoryName(path)!);
                }
                return false;
            },
        };
    }

    private BackupResult Run(TaskDefinition task, string runId = "first", int hour = 0, CancellationToken? cancellation = null)
    {
        using var gate = new PauseGate();
        return new BackupEngine(_platform, _store, new TestLog()).Run(new BackupRequest
        {
            Task = task, RunId = runId, StartedAt = Start.AddHours(hour), TimeZone = TimeZoneInfo.Utc, Trigger = RunTriggers.Manual,
        }, gate, cancellation ?? TestContext.Current.CancellationToken);
    }

    private static byte[] ManifestBytes(StoredSet set, ArchiveAccess access)
    {
        if (set.Storage == SetStorage.Folder)
        {
            return File.ReadAllBytes(Path.Combine(set.Location, SetManifest.FileName));
        }
        using var reader = access.Open(set);
        using var bytes = SetCatalog.ExtractManifest(reader);
        Assert.NotNull(bytes);
        return bytes.ToArray();
    }

    private static string Digest(byte[] bytes) => SetManifest.ToHex(SHA256.HashData(bytes));
}
