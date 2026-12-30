using System.Security.Cryptography;
using System.Text;
using Custos.Core.Archives;
using Custos.Core.Archives.SevenZip;
using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Tests;

/// <summary>Runs of tasks that pack into 7z or ZIP (section 6.5). ZIP runs everywhere, 7z on Windows with 7z.dll.</summary>
public sealed class ArchiveBackupTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Modified = new(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private readonly MemoryFileStateStore _store = new();
    private readonly TestLog _log = new();
    private readonly string _source;

    public ArchiveBackupTests()
    {
        _source = _temp.Combine("Data");
        _temp.WriteFile("Data/a.txt", "alpha", Modified);
        _temp.WriteFile("Data/sub/b.txt", "beta", Modified);
        Directory.CreateDirectory(_temp.Combine("Data", "empty"));
        _platform.ArchivePasswords["pw"] = Password;
    }

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Archives_preserve_long_unicode_names_and_nested_paths(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string name = new string('я', 150) + ".pdf";
        string folder = string.Join('/', Enumerable.Repeat("Long nested backup directory", 12));
        string relative = folder + "/" + name;
        Assert.True(Encoding.UTF8.GetByteCount(name) > 255);
        Assert.True(relative.Length > 260);

        byte[] content = "document"u8.ToArray();
        using var archive = new MemoryStream();
        _platform.Archives.CreateWriter(format).Write(
            [new ArchiveItem { Path = relative, Size = content.Length, Open = () => new MemoryStream(content) }],
            archive, new ArchiveWriteOptions { Level = 0 }, TestContext.Current.CancellationToken);

        archive.Position = 0;
        using var reader = _platform.Archives.OpenReader(format, archive, null);
        var entry = Assert.Single(reader.Entries);
        Assert.Equal(ArchivePaths.ToWindows(relative), entry.Path);
        using var extracted = new MemoryStream();
        reader.Extract([entry.Index], _ => extracted, (_, outcome) => Assert.Equal(ExtractOutcome.Ok, outcome),
            TestContext.Current.CancellationToken);
        Assert.Equal(content, extracted.ToArray());
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void A_full_copy_is_one_archive_with_the_manifest_inside(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        var task = NewTask(format, BackupTypes.Full, destination);

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Success, result.Status);
        string archive = Path.Combine(destination, "Docs 2026-11-01 10-00 (Full)" + Extension(format));
        Assert.Equal([archive], Directory.GetFiles(destination));
        Assert.Equal(new FileInfo(archive).Length, result.BytesWritten);
        Assert.Equal(2, result.FilesProcessed);

        var sets = SetCatalog.Scan(destination, task.Id, Access());
        var set = Assert.Single(sets);
        Assert.Equal(SetStorage.Archive, set.Storage);
        Assert.Equal(format, set.Format);
        Assert.Equal(BackupTypes.Full, set.Header.BackupType);
        Assert.Equal(9, set.Header.SetBytes);

        var contents = Unpack(set, Access());
        Assert.Equal("alpha", contents[@"Data\a.txt"]);
        Assert.Equal("beta", contents[@"Data\sub\b.txt"]);
        var (_, files) = SetCatalog.ReadManifest(set, Access());
        var a = files.Single(f => ArchivePaths.ToWindows(f.Path) == @"Data\a.txt");
        Assert.True(a.InSet);
        using var reader = Access().Open(set);
        Assert.Contains(reader.Entries, e => e.IsFolder && e.Path == @"Data\empty");
        if (format == ArchiveFormats.Zip)
        {
            Assert.Equal(Sha256("alpha"), a.Sha256);
            Assert.Equal(SetManifest.FileName, reader.Entries[^1].Path);
        }
        else
        {
            // 7-Zip packs by path. On Windows it ignores case: custos-set.json comes before Data\, so the manifest has
            // no SHA-256 for these files. 7-Zip of macOS compares with case: Data\ comes first.
            Assert.Equal(OperatingSystem.IsWindows() ? null : Sha256("alpha"), a.Sha256);
            Assert.Contains(reader.Entries, e => e.Path == SetManifest.FileName);
        }

        Assert.NotNull(_store.GetBackupState(task.Id).CompressionRatio);
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void An_encrypted_archive_opens_only_with_its_password(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        var task = NewTask(format, BackupTypes.Full, destination);
        task.Archive.Encrypt = true;
        task.Archive.EncryptNames = true;
        task.Archive.PasswordCredentialId = "pw";

        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);

        var set = Assert.Single(SetCatalog.Scan(destination, task.Id, Access(Password)));
        Assert.False(SetCatalog.IsIncomplete(set.Header));
        Assert.Equal("alpha", Unpack(set, Access(Password))[@"Data\a.txt"]);
        Assert.Empty(SetCatalog.Scan(destination, task.Id, Access("wrong password")));
        var error = Assert.ThrowsAny<Exception>(() => Unpack(set, Access("wrong password")));
        Assert.True(error is ArchiveException or InvalidDataException, error.ToString());
    }

    [Fact]
    public void Encryption_without_a_password_fails_the_run()
    {
        var task = NewTask(ArchiveFormats.Zip, BackupTypes.Full, _temp.Combine("Backup"));
        task.Archive.Encrypt = true;

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(Messages.ArchivePasswordNotSet, result.ErrorMessage);
    }

    [Theory]
    [InlineData(ArchiveFormats.None, "duplicate")]
    [InlineData(ArchiveFormats.None, "folder")]
    [InlineData(ArchiveFormats.Zip, "duplicate")]
    [InlineData(ArchiveFormats.SevenZip, "duplicate")]
    [InlineData(ArchiveFormats.Zip, "folder")]
    [InlineData(ArchiveFormats.SevenZip, "folder")]
    [InlineData(ArchiveFormats.Zip, "manifest")]
    [InlineData(ArchiveFormats.SevenZip, "manifest")]
    public void Flattened_sources_cannot_hide_a_file_or_the_archive_manifest(string format, string conflict)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        var task = NewTask(format, BackupTypes.Full, destination);
        task.Layout.KeepTopDir = false;
        task.Layout.DeleteEmptyDirs = true;
        Assert.Equal(RunStatuses.Success, Run(task, Start, "good").Status);
        string path = conflict switch
        {
            "folder" => "a.txt/child.txt",
            "manifest" => SetManifest.FileName.ToUpperInvariant(),
            _ => "a.txt",
        };
        _temp.WriteFile("Other/" + path, "other file", Modified);
        task.Sources.Add(new TaskSource { Path = _temp.Combine("Other") });

        var result = Run(task, Start.AddDays(1), "conflict");
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(Messages.Format(Messages.CopyPathCollision, conflict == "manifest" ? path : "a.txt"), result.ErrorMessage);
        Assert.Equal("good", _store.GetBackupState(task.Id).LastRunId);
        Assert.Equal("good", Assert.Single(SetCatalog.Scan(destination, task.Id, Access())).Header.RunId);
        Assert.Single(Directory.GetFileSystemEntries(destination));
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Archive_validation_uses_the_unique_names_assigned_to_explicit_files(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        var task = NewTask(format, BackupTypes.Full, destination);
        task.Layout.KeepTopDir = false;
        task.Sources =
        [
            new TaskSource { Kind = SourceKinds.File, Path = _temp.Combine("Data", "a.txt") },
            new TaskSource { Kind = SourceKinds.File, Path = _temp.WriteFile("Other/A.txt", "other", Modified) },
        ];
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var set = Assert.Single(SetCatalog.Scan(destination, task.Id, Access()));
        var entries = Unpack(set, Access());
        Assert.Equal("alpha", entries["a.txt"]);
        Assert.Equal("other", entries["A (2).txt"]);
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("denied")]
    [InlineData("short")]
    [InlineData("long")]
    public void SevenZip_rejects_a_file_lost_after_the_manifest_and_keeps_each_previous_copy(string fault)
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        // A lowercase z sorts after custos-set.json on both case-sensitive and case-insensitive systems.
        string source = _temp.WriteFile("zdata/report.txt", "first", Modified);
        _temp.WriteFile("zdata/empty.txt", string.Empty, Modified);
        var task = NewTask(ArchiveFormats.SevenZip, BackupTypes.Full, _temp.Combine("One"), _temp.Combine("Two"));
        task.Sources = [new TaskSource { Path = _temp.Combine("zdata") }];
        task.Retention.KeepFull = 1;
        task.Archive.Level = 0;
        Assert.Equal(RunStatuses.Success, Run(task, Start, "good").Status);
        File.WriteAllText(source, "second");
        bool manifestOpened = false;
        bool changed = false;
        _platform.ArchivesOverride = new NameSortingArchives(_platform.Archives)
        {
            BeforeOpen = item =>
            {
                if (item.Path == SetManifest.FileName)
                {
                    manifestOpened = true;
                }
                if (manifestOpened && ArchivePaths.ToZip(item.Path) == "zdata/report.txt")
                {
                    changed = true;
                    switch (fault)
                    {
                        case "gone": File.Delete(source); break;
                        case "denied": File.Delete(source); Directory.CreateDirectory(source); break;
                        case "short": File.WriteAllText(source, "s"); break;
                        case "long": File.WriteAllText(source, "second and more"); break;
                    }
                }
            },
        };

        var failed = Run(task, Start.AddDays(1), "failed");
        Assert.True(changed);
        Assert.Equal(RunStatuses.Error, failed.Status);
        Assert.All(failed.Destinations, d => Assert.Equal(RunStatuses.Error, d.Status));
        Assert.Equal("good", _store.GetBackupState(task.Id).LastRunId);
        foreach (var destination in task.Destinations)
        {
            var sets = SetCatalog.Scan(destination.Path, task.Id, Access());
            var set = Assert.Single(sets);
            Assert.Equal("good", set.Header.RunId);
            Assert.Equal(set.Location, Assert.Single(Directory.GetFiles(destination.Path)));
            string target = _temp.Combine("Restore", destination.Id);
            var result = new RestoreEngine(_log).Run(new RestoreRequest
            {
                Sets = sets, Set = set, TargetFolder = target, Access = Access(),
            }, TestContext.Current.CancellationToken);
            Assert.Equal(RunStatuses.Success, result.Status);
            Assert.Equal("first", File.ReadAllText(Path.Combine(target, "zdata", "report.txt")));
            Assert.Equal(string.Empty, File.ReadAllText(Path.Combine(target, "zdata", "empty.txt")));
        }
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("short")]
    [InlineData("short-with-extra")]
    public void An_old_SevenZip_missing_promised_bytes_cannot_replace_the_users_file(string fault)
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        string destination = _temp.Combine("Backup");
        _temp.WriteFile("zdata/report.txt", "complete", Modified);
        _temp.WriteFile("zdata/other.txt", "intact", Modified);
        var task = NewTask(ArchiveFormats.SevenZip, BackupTypes.Full, destination);
        task.Sources = [new TaskSource { Path = _temp.Combine("zdata") }];
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var original = Assert.Single(SetCatalog.Scan(destination, task.Id, Access()));
        var files = Unpack(original, Access());
        const string report = @"zdata\report.txt";
        if (fault == "gone")
        {
            Assert.True(files.Remove(report));
        }
        else
        {
            files[report] = "cut";
            if (fault == "short-with-extra")
            {
                // Directory totals alone cannot prove completeness. Extraction and stored
                // verification must still compare the size of each unhashed source file.
                files["extra.txt"] = "12345";
            }
        }
        SevenZipCheck.RewriteTextArchive(_platform.Archives, original.Location, files);

        var sets = SetCatalog.Scan(destination, task.Id, Access());
        var set = Assert.Single(sets);
        Assert.Equal(fault != "short-with-extra", SetCatalog.IsIncomplete(set.Header));
        string local = _temp.WriteFile("Recovered/zdata/report.txt", "local", Modified);
        var result = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Sets = sets, Set = set, TargetFolder = _temp.Combine("Recovered"), Access = Access(), Existing = RestoreExisting.Overwrite,
        }, TestContext.Current.CancellationToken);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.True(result.SourceIncomplete);
        Assert.Equal(1, result.FilesFailed);
        Assert.Equal("local", File.ReadAllText(local));
        Assert.Equal("intact", File.ReadAllText(_temp.Combine("Recovered", "zdata", "other.txt")));

        task.Verify.StoredEveryDays = 1;
        var check = Run(task, Start.AddDays(1));
        Assert.Equal(RunStatuses.Error, check.Status);
        Assert.Contains(check.Verify.Checks, item => item.RunId == set.Header.RunId && !item.Ok);
    }

    [Theory]
    [InlineData(BackupTypes.Incremental, true, BackupTypes.Full)]
    [InlineData(BackupTypes.Incremental, false, BackupTypes.Full)]
    [InlineData(BackupTypes.Differential, true, BackupTypes.Full)]
    [InlineData(BackupTypes.Differential, false, BackupTypes.Differential)]
    public void A_known_gap_in_the_required_SevenZip_chain_forces_a_new_full(string nextType, bool breakFull, string expected)
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        string destination = _temp.Combine("Backup");
        var task = NewTask(ArchiveFormats.SevenZip, BackupTypes.Incremental, destination);
        task.Archive.Level = 0;
        task.Sources = [new TaskSource { Path = _temp.Combine("zdata") }];
        _temp.WriteFile("zdata/report.txt", "report", Modified);
        Assert.Equal(RunStatuses.Success, Run(task, Start, "base").Status);
        _temp.WriteFile("zdata/second.txt", "two", Modified);
        Assert.Equal(BackupTypes.Incremental, Run(task, Start.AddDays(1), "middle").BackupType);
        _temp.WriteFile("zdata/third.txt", "three", Modified);
        Assert.Equal(BackupTypes.Incremental, Run(task, Start.AddDays(2), "last").BackupType);

        var damaged = SetCatalog.Scan(destination, task.Id, Access()).Single(s => s.Header.RunId == (breakFull ? "base" : "middle"));
        var files = Unpack(damaged, Access());
        Assert.True(files.Remove(breakFull ? @"zdata\report.txt" : @"zdata\second.txt"));
        SevenZipCheck.RewriteTextArchive(_platform.Archives, damaged.Location, files);
        task.BackupType = nextType;
        _temp.WriteFile("zdata/today.txt", "today", Modified);
        var next = Run(task, Start.AddDays(3), "new");
        Assert.Equal(RunStatuses.Success, next.Status);
        Assert.Equal(expected, next.BackupType);

        var sets = SetCatalog.Scan(destination, task.Id, Access());
        string target = _temp.Combine("Recovered");
        var restored = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Sets = sets, Set = sets.Single(s => s.Header.RunId == "new"), TargetFolder = target, Access = Access(),
        }, TestContext.Current.CancellationToken);
        Assert.Equal(RunStatuses.Success, restored.Status);
        Assert.Equal("report", File.ReadAllText(Path.Combine(target, "zdata", "report.txt")));
        Assert.Equal("two", File.ReadAllText(Path.Combine(target, "zdata", "second.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_missing_SevenZip_file_matters_only_when_the_selected_date_inherits_it(bool replaced)
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        string destination = _temp.Combine("Backup");
        var task = NewTask(ArchiveFormats.SevenZip, BackupTypes.Incremental, destination);
        task.Archive.Level = 0;
        task.Sources = [new TaskSource { Path = _temp.Combine("zdata") }];
        _temp.WriteFile("zdata/report.txt", "first", Modified);
        Assert.Equal(RunStatuses.Success, Run(task, Start, "full").Status);
        _temp.WriteFile("zdata/second.txt", "two", Modified);
        if (replaced)
        {
            _temp.WriteFile("zdata/report.txt", "replacement", Modified.AddHours(1));
        }
        var increment = Run(task, Start.AddDays(1), "increment");
        Assert.Equal(RunStatuses.Success, increment.Status);
        Assert.Equal(BackupTypes.Incremental, increment.BackupType);

        // Keep the early manifest, but remove the file it promised from the full archive.
        var full = SetCatalog.Scan(destination, task.Id, Access()).Single(s => s.Header.RunId == "full");
        Assert.Null(Assert.Single(SetCatalog.ReadManifest(full, Access()).Files).Sha256);
        var files = Unpack(full, Access());
        Assert.True(files.Remove(@"zdata\report.txt"));
        SevenZipCheck.RewriteTextArchive(_platform.Archives, full.Location, files);
        var sets = SetCatalog.Scan(destination, task.Id, Access());
        Assert.True(SetCatalog.IsIncomplete(sets.Single(s => s.Header.RunId == "full").Header));
        string target = _temp.Combine("Recovered");
        var request = new RestoreRequest
        {
            Sets = sets, Set = sets.Single(s => s.Header.RunId == "increment"), TargetFolder = target, Access = Access(),
        };
        var restore = new RestoreEngine(_log);
        var token = TestContext.Current.CancellationToken;
        Assert.False(SetCatalog.IsIncomplete(request.Set.Header));
        var preview = restore.Preview(request, token);
        Assert.False(Directory.Exists(target));
        Assert.Equal(replaced ? 0 : 1, preview.Conflicts);
        Assert.Equal(!replaced, preview.SourceIncomplete);

        var result = restore.Run(request, token);
        Assert.Equal(replaced ? RunStatuses.Success : RunStatuses.Error, result.Status);
        Assert.Equal(replaced ? 0 : 1, result.FilesFailed);
        Assert.Equal("two", File.ReadAllText(Path.Combine(target, "zdata", "second.txt")));
        string report = Path.Combine(target, "zdata", "report.txt");
        if (replaced)
        {
            Assert.Equal("replacement", File.ReadAllText(report));
        }
        else
        {
            Assert.False(File.Exists(report));
        }
        Assert.Equal(preview.SourceIncomplete, result.SourceIncomplete);
    }

    [Fact]
    public void An_older_SevenZip_version_can_be_rescued_but_cannot_overwrite_a_live_file()
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        string destination = _temp.Combine("Backup");
        var task = NewTask(ArchiveFormats.SevenZip, BackupTypes.Incremental, destination);
        task.Sources = [new TaskSource { Path = _temp.Combine("zdata") }];
        _temp.WriteFile("zdata/report.txt", "first", Modified);
        Assert.Equal(RunStatuses.Success, Run(task, Start, "full").Status);
        _temp.WriteFile("zdata/report.txt", "second", Modified.AddHours(1));
        Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(1), "increment").Status);
        var increment = SetCatalog.Scan(destination, task.Id, Access()).Single(s => s.Header.RunId == "increment");
        var payloads = Unpack(increment, Access());
        Assert.True(payloads.Remove(@"zdata\report.txt"));
        SevenZipCheck.RewriteTextArchive(_platform.Archives, increment.Location, payloads);
        var sets = SetCatalog.Scan(destination, task.Id, Access());
        var selected = sets.Single(s => s.Header.RunId == "increment");
        Assert.True(SetCatalog.IsIncomplete(selected.Header));
        string target = _temp.Combine("Recovered");
        var request = new RestoreRequest
        {
            Sets = sets, Set = selected, TargetFolder = target, Access = Access(), Existing = RestoreExisting.Overwrite,
        };
        var rescued = new RestoreEngine(_log).Run(request, TestContext.Current.CancellationToken);
        Assert.Equal(RunStatuses.Warning, rescued.Status);
        Assert.True(rescued.SourceIncomplete);
        string local = Path.Combine(target, "zdata", "report.txt");
        Assert.Equal("first", File.ReadAllText(local));
        File.WriteAllText(local, "local");
        var repeated = new RestoreEngine(_log).Run(request, TestContext.Current.CancellationToken);
        Assert.Equal(RunStatuses.Warning, repeated.Status);
        Assert.Equal(1, repeated.FilesSkipped);
        Assert.Equal("local", File.ReadAllText(local));
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip, false)]
    [InlineData(ArchiveFormats.SevenZip, false)]
    [InlineData(ArchiveFormats.Zip, true)]
    [InlineData(ArchiveFormats.SevenZip, true)]
    public void Two_reads_of_the_same_source_cannot_publish_conflicting_archive_entries(string format, bool missing)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        string source = _temp.WriteFile("apple/report.txt", "first", Modified);
        var task = NewTask(format, BackupTypes.Full, destination);
        task.Sources = [new TaskSource { Path = _temp.Combine("apple") }, new TaskSource { Kind = SourceKinds.File, Path = source }];
        Assert.Equal(RunStatuses.Success, Run(task, Start, "good").Status);
        int reads = 0;
        _platform.ArchivesOverride = new NameSortingArchives(_platform.Archives)
        {
            BeforeOpen = item =>
            {
                if (item.Path.EndsWith("report.txt", StringComparison.Ordinal) && ++reads == 2)
                {
                    if (missing)
                    {
                        File.Delete(source);
                    }
                    else
                    {
                        _temp.WriteFile("apple/report.txt", "other", Modified);
                    }
                }
            },
        };
        var failed = Run(task, Start.AddDays(1), "changed");
        Assert.Equal(2, reads);
        Assert.Equal(RunStatuses.Error, failed.Status);
        Assert.Equal("good", Assert.Single(SetCatalog.Scan(destination, task.Id, Access())).Header.RunId);
        Assert.Single(Directory.GetFiles(destination));
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip, true)]
    [InlineData(ArchiveFormats.Zip, false)]
    [InlineData(ArchiveFormats.SevenZip, true)]
    [InlineData(ArchiveFormats.SevenZip, false)]
    public void A_legacy_archive_with_duplicate_entries_fails_stored_verification(string format, bool duplicatePayload)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        var task = NewTask(format, BackupTypes.Full, destination);
        _temp.WriteFile("zdata/report.txt", "first", Modified);
        task.Sources = [new TaskSource { Path = _temp.Combine("zdata") }];
        Assert.Equal(RunStatuses.Success, Run(task, Start, "old").Status);
        var original = Assert.Single(SetCatalog.Scan(destination, task.Id, Access()));
        var (header, listing) = SetCatalog.ReadManifest(original, Access());
        var file = Assert.Single(listing);
        if (!duplicatePayload)
        {
            listing.Add(file);
        }
        using var manifest = new MemoryStream();
        SetManifest.Write(manifest, header, listing);
        var payload = new ArchiveItem { Path = file.Path, Size = 5, Open = () => new MemoryStream("first"u8.ToArray()) };
        var items = new List<ArchiveItem>
        {
            new() { Path = SetManifest.FileName, Size = manifest.Length, Separate = true, Open = () => new MemoryStream(manifest.ToArray()) },
            payload,
        };
        if (duplicatePayload)
        {
            items.Add(payload);
        }
        using (var stream = File.Create(original.Location))
        {
            _platform.Archives.CreateWriter(format).Write(items, stream, new ArchiveWriteOptions { Level = 0 }, TestContext.Current.CancellationToken);
        }
        if (duplicatePayload)
        {
            var sets = SetCatalog.Scan(destination, task.Id, Access());
            var set = Assert.Single(sets);
            Assert.True(SetCatalog.IsIncomplete(set.Header));
            string local = _temp.WriteFile("Recovered/zdata/report.txt", "keep", Modified);
            var result = new RestoreEngine(_log).Run(new RestoreRequest
            {
                Sets = sets, Set = set, TargetFolder = _temp.Combine("Recovered"), Access = Access(), Existing = RestoreExisting.Overwrite,
            }, TestContext.Current.CancellationToken);
            Assert.Equal(RunStatuses.Error, result.Status);
            Assert.Equal("keep", File.ReadAllText(local));
        }
        task.Verify.StoredEveryDays = 1;
        var next = Run(task, Start.AddDays(1), "new");
        Assert.Equal(RunStatuses.Error, next.Status);
        Assert.Contains(next.Verify.Checks, item => item.RunId == "old" && !item.Ok);
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Archive_counts_both_paths_when_a_file_is_also_selected_separately(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        string source = _temp.WriteFile("apple/report.txt", "first", Modified);
        var task = NewTask(format, BackupTypes.Full, destination);
        task.Sources = [new TaskSource { Path = _temp.Combine("apple") }, new TaskSource { Kind = SourceKinds.File, Path = source }];
        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        var set = Assert.Single(SetCatalog.Scan(destination, task.Id, Access()));
        Assert.False(SetCatalog.IsIncomplete(set.Header));
        Assert.Equal(2, set.Header.SetFileCount);
        Assert.Equal(10, set.Header.SetBytes);
        var files = Unpack(set, Access());
        Assert.Equal("first", files[@"apple\report.txt"]);
        Assert.Equal("first", files["report.txt"]);
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void An_incremental_archive_holds_only_changes_and_finds_its_full_archive(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        var task = NewTask(format, BackupTypes.Incremental, destination);

        Assert.Equal(BackupTypes.Full, Run(task, Start, "run-1").BackupType);
        _temp.WriteFile("Data/a.txt", "alpha 2", Modified.AddHours(1));
        var second = Run(task, Start.AddDays(1), "run-2");

        Assert.Equal(RunStatuses.Success, second.Status);
        Assert.Equal(BackupTypes.Incremental, second.BackupType);
        Assert.Equal(11, second.SourceVolumeBytes);
        Assert.Equal(11, second.SourceBytes);
        var sets = SetCatalog.Scan(destination, task.Id, Access());
        Assert.Equal(2, sets.Count);
        Assert.All(sets, set => Assert.False(SetCatalog.IsIncomplete(set.Header)));
        Assert.Equal("run-1", sets[1].Header.ParentFullRunId);
        var contents = Unpack(sets[1], Access());
        Assert.Equal("alpha 2", contents[@"Data\a.txt"]);
        Assert.False(contents.ContainsKey(@"Data\sub\b.txt"));
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Retention_by_count_deletes_old_archives(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        var task = NewTask(format, BackupTypes.Full, destination);
        task.Retention = new RetentionOptions { Mode = RetentionModes.Count, KeepFull = 2 };

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(RunStatuses.Success, Run(task, Start.AddDays(i)).Status);
        }

        var sets = SetCatalog.Scan(destination, task.Id, Access());
        Assert.Equal(["Docs 2026-11-02 10-00 (Full)", "Docs 2026-11-03 10-00 (Full)"], sets.Select(s => s.Header.SetName));
        Assert.Equal(2, Directory.GetFiles(destination).Length);
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Every_destination_gets_the_same_archive_and_it_is_verified(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string first = _temp.Combine("One");
        string second = _temp.Combine("Two");
        var task = NewTask(format, BackupTypes.Full, first, second);
        task.Verify.EveryRuns = 1;

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Success, result.Status);
        byte[] one = File.ReadAllBytes(Assert.Single(Directory.GetFiles(first)));
        byte[] two = File.ReadAllBytes(Assert.Single(Directory.GetFiles(second)));
        Assert.Equal(one, two);
        Assert.Contains(_log.Lines, l => l.Message == Messages.Format(Messages.VerifyNewOk, first));
        Assert.Contains(_log.Lines, l => l.Message == Messages.Format(Messages.VerifyNewOk, second));
        Assert.Equal(0, _store.GetBackupState(task.Id).RunsSinceVerify);
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void A_damaged_stored_archive_makes_the_run_an_error(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        var task = NewTask(format, BackupTypes.Full, destination);
        task.Archive.Level = 0;
        task.Verify.StoredEveryDays = 1;

        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        Assert.NotNull(_store.GetBackupState(task.Id).StoredCheckedAt);
        string archive = Assert.Single(Directory.GetFiles(destination));
        byte[] bytes = File.ReadAllBytes(archive);
        int at = IndexOf(bytes, Encoding.UTF8.GetBytes("alpha"));
        Assert.True(at >= 0, "Level 0 stores the data as it is.");
        bytes[at] = (byte)'A';
        File.WriteAllBytes(archive, bytes);

        var sets = SetCatalog.Scan(destination, task.Id, Access());
        string target = _temp.Combine("Recovered");
        var restored = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Sets = sets, Set = Assert.Single(sets), TargetFolder = target, Access = Access(),
        }, TestContext.Current.CancellationToken);
        Assert.Equal(RunStatuses.Error, restored.Status);
        Assert.False(File.Exists(Path.Combine(target, "Data", "a.txt")));
        Assert.True(restored.SourceIncomplete);

        var result = Run(task, Start.AddDays(2));

        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains("Docs 2026-11-01 10-00 (Full)", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(2, Directory.GetFiles(destination).Length);
    }

    [Fact]
    public void Stored_copies_are_not_verified_again_before_their_time()
    {
        var task = NewTask(ArchiveFormats.Zip, BackupTypes.Full, _temp.Combine("Backup"));
        task.Verify.StoredEveryDays = 7;

        Run(task, Start);
        var checkedAt = _store.GetBackupState(task.Id).StoredCheckedAt;
        Run(task, Start.AddDays(1));

        Assert.Equal(checkedAt, _store.GetBackupState(task.Id).StoredCheckedAt);
    }

    [Theory]
    [InlineData(5, "LZMA2")]
    [InlineData(9, "LZMA2")]
    [InlineData(0, "Copy")]
    public void SevenZip_compresses_with_LZMA2_and_level_0_only_stores(int level, string method)
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        string destination = _temp.Combine("Backup");
        var task = NewTask(ArchiveFormats.SevenZip, BackupTypes.Full, destination);
        task.Archive.Level = level;

        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);

        var set = Assert.Single(SetCatalog.Scan(destination, task.Id, Access()));
        using var reader = Access().Open(set);
        var entry = reader.Entries.Single(e => e.Path == @"Data\a.txt");
        Assert.NotNull(entry.Method);
        Assert.StartsWith(method, entry.Method, StringComparison.Ordinal);
    }

    [Fact]
    public void Volumes_are_numbered_and_read_back_as_one_archive()
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        var random = new byte[3 * 1024 * 1024];
        new Random(42).NextBytes(random);
        File.WriteAllBytes(_temp.Combine("Data", "big.bin"), random);
        string destination = _temp.Combine("Backup");
        var task = NewTask(ArchiveFormats.SevenZip, BackupTypes.Full, destination);
        task.Archive.SplitMb = 1;
        task.Verify.EveryRuns = 1;

        var result = Run(task, Start);

        Assert.Equal(RunStatuses.Success, result.Status);
        var names = Directory.GetFiles(destination).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.True(names.Count >= 3, string.Join(", ", names));
        Assert.Equal("Docs 2026-11-01 10-00 (Full).7z.001", names[0]);
        var set = Assert.Single(SetCatalog.Scan(destination, task.Id, Access()));
        Assert.Equal(names.Count, set.Parts.Count);
        using var reader = Access().Open(set);
        var entry = reader.Entries.Single(e => e.Path == @"Data\big.bin");
        using var output = new MemoryStream();
        reader.Extract([entry.Index], _ => output, (_, outcome) => Assert.Equal(ExtractOutcome.Ok, outcome), TestContext.Current.CancellationToken);
        Assert.Equal(random, output.ToArray());
    }

    [Fact]
    public void Without_7z_only_the_7z_task_fails_and_says_why()
    {
        _platform.ArchivesOverride = new ArchiveProvider(_temp.Combine("missing", "7z.dll"));
        var sevenZip = NewTask(ArchiveFormats.SevenZip, BackupTypes.Full, _temp.Combine("Seven"));
        var zip = NewTask(ArchiveFormats.Zip, BackupTypes.Full, _temp.Combine("Zip"));

        var failed = Run(sevenZip, Start);
        var fine = Run(zip, Start);

        Assert.Equal(RunStatuses.Error, failed.Status);
        Assert.Contains(OperatingSystem.IsWindows() ? "7z.dll" : "7z", failed.ErrorMessage, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_temp.Combine("Seven")) && Directory.GetFiles(_temp.Combine("Seven")).Length > 0);
        Assert.Equal(RunStatuses.Success, fine.Status);
    }

    [Fact]
    public void SevenZip_abort_is_a_cancellation_only_when_the_client_requested_stop()
    {
        using var stop = new CancellationTokenSource();

        Assert.Throws<ArchiveException>(() => SevenZipWriter.CheckUpdateResult(SevenZipConst.E_ABORT, stop.Token));
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => SevenZipWriter.CheckUpdateResult(SevenZipConst.E_ABORT, stop.Token));
        var memory = Assert.Throws<ArchiveException>(() => SevenZipWriter.CheckUpdateResult(SevenZipConst.E_OUTOFMEMORY, stop.Token));
        Assert.Equal(Messages.SevenZipEncodingMemory, memory.Message);
    }

    [Fact]
    public void SevenZip_accepts_a_dictionary_and_an_automatic_thread_ceiling()
    {
        SevenZipCheck.SkipUnlessAvailable(ArchiveFormats.SevenZip);
        var library = SevenZipLibrary.Load(Environment.GetEnvironmentVariable("CUSTOS_7Z_DLL")!);
        const int dictionary = 4 * 1024;
        var plan = SevenZipCompression.Fit(new ArchiveOptions { Level = 7, SevenZipDictionaryBytes = dictionary }, 4, 64 * 1024 * 1024);
        Assert.NotNull(plan);
        byte[] data = new byte[80 * 1024];
        new Random(101).NextBytes(data);
        using var archive = new MemoryStream();
        new SevenZipWriter(library).Write([new ArchiveItem { Path = "sample.bin", Size = data.Length, Open = () => new MemoryStream(data) }],
            archive, new ArchiveWriteOptions { Level = 7, Compression = plan }, TestContext.Current.CancellationToken);
        archive.Position = 0;
        using var reader = _platform.Archives.OpenReader(ArchiveFormats.SevenZip, archive, null);
        var entry = Assert.Single(reader.Entries);
        Assert.Equal("LZMA2:12", entry.Method);
        using var extracted = new MemoryStream();
        reader.Extract([entry.Index], _ => extracted, (_, outcome) => Assert.Equal(ExtractOutcome.Ok, outcome), TestContext.Current.CancellationToken);
        Assert.Equal(data, extracted.ToArray());
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void A_cancelled_archive_run_leaves_no_partial_files(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        string destination = _temp.Combine("Backup");
        var task = NewTask(format, BackupTypes.Full, destination);
        using var cancellation = new CancellationTokenSource();
        var engine = new BackupEngine(_platform, _store, _log, p =>
        {
            if (p.Phase == BackupPhases.Copy)
            {
                cancellation.Cancel();
            }
        });
        using var gate = new PauseGate();

        var result = engine.Run(Request(task, Start, "run-1"), gate, cancellation.Token);

        Assert.Equal(RunStatuses.Aborted, result.Status);
        Assert.Empty(Directory.GetFiles(destination));
    }

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Debug_is_opt_in_and_reports_archive_stages_without_secrets(string format)
    {
        SevenZipCheck.SkipUnlessAvailable(format);
        var task = NewTask(format, BackupTypes.Full, _temp.Combine("Backup"));
        task.Archive.Encrypt = true;
        task.Archive.PasswordCredentialId = "pw";

        Assert.Equal(RunStatuses.Success, Run(task, Start).Status);
        Assert.DoesNotContain(_log.Lines, line => line.Level == RunLogLevel.Debug);

        var engine = new BackupEngine(_platform, _store, _log);
        using var gate = new PauseGate();
        var result = engine.Run(Request(task, Start.AddHours(1), "debug-run", debug: true), gate, TestContext.Current.CancellationToken);
        Assert.Equal(RunStatuses.Success, result.Status);

        var debug = _log.Lines.Where(line => line.Level == RunLogLevel.Debug).Select(line => line.Message).ToArray();
        Assert.Contains(debug, text => text.Contains("Memory (before_encoding", StringComparison.Ordinal));
        Assert.Contains(debug, text => text.Contains("planned_bytes=9", StringComparison.Ordinal));
        Assert.Contains(debug, text => text.Contains("Stage publish_archive", StringComparison.Ordinal));
        Assert.Contains(debug, text => text.Contains("status=success", StringComparison.Ordinal));
        Assert.DoesNotContain(debug, text => text.Contains(Password, StringComparison.Ordinal) || text.Contains(_source, StringComparison.Ordinal));
        if (format == ArchiveFormats.SevenZip)
        {
            Assert.Contains(debug, text => text.Contains("7-Zip UpdateItems: HRESULT=0x00000000", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_failed_archive_write_reports_its_operation_and_offset()
    {
        var target = new StreamTarget(new object(), new FailingOutput());
        using var output = new MultiTargetStream([target], (_, _) => { });
        output.Seek(32, SeekOrigin.Begin);

        Assert.Throws<AllTargetsFailedException>(() => output.Write(new byte[64]));

        Assert.Equal(("Write", 32L, (long?)64), target.FailedRequest);
        Assert.Equal(unchecked((int)0x800705AA), target.Error?.HResult);
    }

    private sealed class FailingOutput : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("Write failed", unchecked((int)0x800705AA));
    }

    private TaskDefinition NewTask(string format, string type, params string[] destinations) => new()
    {
        Name = "Docs",
        BackupType = type,
        Sources = [new TaskSource { Path = _source }],
        Destinations = [.. destinations.Select(d => new TaskDestination { Kind = DestinationKinds.Local, Path = d })],
        Vss = new VssOptions { Enabled = false },
        Copy = new CopyOptions { ReadRetries = 0 },
        Archive = new ArchiveOptions { Format = format, Level = 5 },
    };

    private ArchiveAccess Access(string? password = null) => new(_platform.Archives, password);

    private BackupResult Run(TaskDefinition task, DateTimeOffset startedAt, string? runId = null)
    {
        var engine = new BackupEngine(_platform, _store, _log);
        using var gate = new PauseGate();
        return engine.Run(Request(task, startedAt, runId ?? Guid.NewGuid().ToString()), gate, TestContext.Current.CancellationToken);
    }

    private static BackupRequest Request(TaskDefinition task, DateTimeOffset startedAt, string runId, bool debug = false) => new()
    {
        Task = task,
        RunId = runId,
        Trigger = RunTriggers.Manual,
        StartedAt = startedAt,
        TimeZone = TimeZoneInfo.Utc,
        LogEveryFile = true,
        DebugLogging = debug,
    };

    /// <summary>Every file of an archive set as text, by path.</summary>
    private static Dictionary<string, string> Unpack(StoredSet set, ArchiveAccess access)
    {
        using var reader = access.Open(set);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffers = new Dictionary<int, MemoryStream>();
        reader.Extract(
            [.. reader.Entries.Where(e => !e.IsFolder).Select(e => e.Index)],
            e => buffers[e.Index] = new MemoryStream(),
            (e, outcome) =>
            {
                if (outcome != ExtractOutcome.Ok)
                {
                    throw new ArchiveException(outcome.ToString());
                }

                result[e.Path] = Encoding.UTF8.GetString(buffers[e.Index].ToArray());
            },
            TestContext.Current.CancellationToken);
        return result;
    }

    private static string Extension(string format) => format == ArchiveFormats.Zip ? ".zip" : ".7z";

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (int i = 0; i + pattern.Length <= data.Length; i++)
        {
            if (data.AsSpan(i, pattern.Length).SequenceEqual(pattern))
            {
                return i;
            }
        }

        return -1;
    }

    private static string Sha256(string text) => SetManifest.ToHex(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
