using System.IO.Compression;
using System.Security.Cryptography;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class RecoveryCheckTests : IDisposable
{
    private static readonly DateTime When = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData("x"u8));
    private static readonly ManifestFile FileEntry = new("data/a", 1, When, true, Digest);
    private readonly TempFolder _temp = new();
    private readonly ArchiveAccess _access = new(new TestPlatform().Archives, null);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Header_and_list_are_taken_from_the_same_single_open_and_detached_from_the_scanned_header()
    {
        var (set, item) = Folder(Full(), FileEntry);
        string changed = _temp.Combine("other.json");
        File.WriteAllBytes(changed, Manifest(Full(), [FileEntry with { Path = "data/b" }]));
        int opens = 0;
        using var store = new LocalStore(_temp.Path)
        {
            OpenConfinedFile = path => File.OpenRead(++opens == 1 ? path : changed),
        };
        var result = Assert.Single(RecoveryCheck.Read([set], _access.WithStore(store), new(1, [item]), TestContext.Current.CancellationToken));

        Assert.Equal(1, opens);
        Assert.NotSame(set.Header, result.Set.Header);
        set.Header.Sources[0].Target = "changed";
        Assert.Equal("data", Assert.Single(result.Set.Header.Sources).Target);
        Assert.Equal(FileEntry, Assert.Single(result.Files));
    }

    [Fact]
    public void Changed_cached_source_or_changed_list_on_media_is_rejected()
    {
        var (set, item) = Folder(Full(), FileEntry);
        set.Header.Sources[0].Path += "-other";
        Reject(set, item);
        set.Header.Sources[0].Path = Full().Sources[0].Path;
        File.WriteAllBytes(Path.Combine(set.Location, SetManifest.FileName), Manifest(Full(), [FileEntry with { Path = "data/b" }]));
        Reject(set, item);
    }

    [Fact]
    public void Only_the_finished_runs_own_writing_marker_can_remain_on_locked_media()
    {
        var (set, item) = Folder(Full(), FileEntry);
        using var store = new LocalStore(_temp.Path);
        var marker = new UnfinishedMarker.Info(item.TaskId, item.RunId, UnfinishedMarker.Writing, When);
        UnfinishedMarker.Write(store, set.Location, marker);
        Assert.Single(RecoveryCheck.Read([set], _access, new(1, [item]), TestContext.Current.CancellationToken));
        UnfinishedMarker.Write(store, set.Location, marker with { State = UnfinishedMarker.Removing });
        Reject(set, item);
        UnfinishedMarker.Write(store, set.Location, marker with { RunId = "other", State = UnfinishedMarker.MappedInPlaceWriting });
        Reject(set, item);
    }

    [Theory]
    [InlineData(BackupTypes.Incremental)]
    [InlineData(BackupTypes.Differential)]
    public void The_baseline_and_each_inherited_file_must_agree(string type)
    {
        var (first, original) = Folder(Full(), FileEntry);
        var next = Full();
        next.BackupType = type;
        next.RunId = next.SetName = "new";
        next.ParentFullRunId = original.RunId;
        next.ParentFullSetName = original.SetName;
        next.PreviousRunId = type == BackupTypes.Incremental ? original.RunId : null;
        next.SetBytes = next.SetFileCount = 0;
        var inherited = FileEntry with { InSet = false };
        var (second, item) = Folder(next, inherited);
        var chain = new RecoveryBundle(1, [original, item]);
        var token = TestContext.Current.CancellationToken;
        var verified = RecoveryCheck.Read([first, second], _access, chain, token);
        Assert.Equal(inherited, Assert.Single(verified[1].Files));

        Assert.Throws<InvalidDataException>(() => RecoveryCheck.Read([second], _access, chain, token));
        Assert.Throws<InvalidDataException>(() => RecoveryCheck.Read([second, first], _access, chain, token));
        foreach (var invalid in new[]
        {
            inherited with { Sha256 = null }, inherited with { Sha256 = new string('a', 64) },
            inherited with { Path = "data/b" }, inherited with { Size = 0 }, inherited with { ModifiedUtc = When.AddSeconds(1) },
        })
        {
            (second, item) = Folder(next, invalid);
            Assert.Throws<InvalidDataException>(() => RecoveryCheck.Read([first, second], _access, new(1, [original, item]), token));
        }
        next.ParentFullRunId = "other";
        (second, item) = Folder(next, inherited);
        item = item with { PreviousRunId = original.RunId };
        Assert.Throws<InvalidDataException>(() => RecoveryCheck.Read([first, second], _access, new(1, [original, item]), token));
    }

    [Fact]
    public void Even_a_matching_digest_cannot_assert_completeness_without_full_coverage()
    {
        foreach (var file in new[]
        {
            FileEntry with { Sha256 = null }, FileEntry with { Sha256 = new string('g', 64) },
            FileEntry with { Size = 2 }, FileEntry with { InSet = false },
        })
        {
            var (set, item) = Folder(Full(), file);
            Reject(set, item);
        }
        var header = Full();
        header.HasMissingSourceData = true;
        var incomplete = Folder(header, FileEntry);
        Reject(incomplete.Set, incomplete.Item);
        header.HasMissingSourceData = false;
        header.FileCount++;
        var missing = Folder(header, FileEntry);
        Reject(missing.Set, missing.Item);
    }

    [Theory]
    [InlineData("../other", null)]
    [InlineData("/rooted", null)]
    [InlineData(@"c:\outside", null)]
    [InlineData("data/a", "../outside")]
    [InlineData("data/a", SetManifest.FileName)]
    public void Logical_and_physical_paths_must_be_safe(string logical, string? physical)
    {
        var header = Full();
        if (physical is not null)
        {
            header.FormatVersion = SetManifestHeader.MappedPathsVersion;
        }
        var (set, item) = Folder(header, FileEntry with { Path = logical, PhysicalPath = physical });
        Reject(set, item);
    }

    [Theory]
    [InlineData(@"data\a")]
    [InlineData("data")]
    [InlineData("data/a/b")]
    public void Duplicate_names_and_parent_file_collisions_are_rejected(string alias)
    {
        var header = Full();
        header.FileCount = header.SetFileCount = header.SetBytes = 2;
        var (set, item) = Folder(header, FileEntry, FileEntry with { Path = alias });
        Reject(set, item);
    }

    [Fact]
    public void Dump_only_sets_require_a_nonempty_successful_dump_with_a_hash()
    {
        var header = Full();
        header.SetFileCount = 0;
        header.Sources.Clear();
        var dump = new ManifestDatabase
        {
            File = "db/mysql/test.sql", Engine = DbEngines.MySql, Name = "test", Server = "local",
            Ok = true, Bytes = 1, Sha256 = Digest,
        };
        header.Databases.Add(dump);
        var (set, item) = Folder(header);
        Assert.Empty(Assert.Single(RecoveryCheck.Read([set], _access, new(1, [item]), TestContext.Current.CancellationToken)).Files);
        dump.Sha256 = null;
        (set, item) = Folder(header);
        Reject(set, item);
        dump.Sha256 = Digest;
        header.SetBytes = 0;
        dump.Bytes = 0;
        (set, item) = Folder(header);
        Reject(set, item);
    }

    [Theory]
    [InlineData(null, 1, true)]
    [InlineData("CUSTOS-SET.JSON", 1, false)]
    [InlineData(SetManifest.FileName, 1, false)]
    [InlineData("data/a", 1, false)]
    [InlineData("unlisted", 1, false)]
    [InlineData(null, 2, false)]
    [InlineData(null, 0, false)]
    public void Zip_members_must_match_the_manifest_without_ambiguity(string? extra, int size, bool accepted)
    {
        var (set, item) = Zip(FileEntry, extra, size);
        if (accepted)
        {
            var result = Assert.Single(RecoveryCheck.Read([set], _access, new(1, [item]), TestContext.Current.CancellationToken));
            Assert.Equal(FileEntry, Assert.Single(result.Files));
        }
        else
        {
            Reject(set, item);
        }
    }

    [Theory]
    [InlineData(UnfinishedMarker.FileName)]
    [InlineData(".custos-test-data")]
    public void Plain_folder_working_names_are_valid_user_files_inside_a_zip(string name)
    {
        var entry = FileEntry with { Path = name };
        var (folder, receipt) = Folder(Full(), entry);
        Reject(folder, receipt);
        var (set, item) = Zip(entry, null, 1);
        var result = Assert.Single(RecoveryCheck.Read([set], _access, new(1, [item]), TestContext.Current.CancellationToken));
        Assert.Equal(entry, Assert.Single(result.Files));
    }

    [Fact]
    public void A_rooted_zip_member_cannot_replace_the_receipted_relative_name()
    {
        var (set, item) = Zip(FileEntry, null, 1, "/data/a");
        using var reader = _access.Open(set);
        Assert.Contains(reader.Entries, entry => entry.Path == @"data\a" && entry.HadLeadingSeparator);
        Reject(set, item);
    }

    private (StoredSet Set, RecoveryReceipt Item) Zip(ManifestFile entry, string? extra, int size, string? member = null)
    {
        var header = Full();
        byte[] manifest = Manifest(header, [entry]);
        string path = _temp.Combine("set.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Add(zip, SetManifest.FileName, manifest);
            if (size != 0)
            {
                Add(zip, member ?? entry.Path, size == 1 ? "x"u8.ToArray() : new byte[size]);
            }
            if (extra is not null)
            {
                Add(zip, extra, manifest);
            }
        }
        var set = new StoredSet(path, header) { Storage = SetStorage.Archive, Format = ArchiveFormats.Zip, Parts = [path] };
        var item = Receipt(header, manifest) with { Storage = ArchiveFormats.Zip };
        return (set, item);

        static void Add(ZipArchive zip, string name, byte[] bytes)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(bytes);
        }
    }

    [Fact]
    public void Cancellation_is_not_a_verification_failure()
    {
        var (set, item) = Folder(Full(), FileEntry);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => RecoveryCheck.Read([set], _access, new(1, [item]), stop.Token));
    }

    private void Reject(StoredSet set, RecoveryReceipt item) =>
        Assert.Throws<InvalidDataException>(() => RecoveryCheck.Read([set], _access, new(1, [item]), TestContext.Current.CancellationToken));

    private static SetManifestHeader Full() => new()
    {
        TaskId = "docs", TaskName = "Docs", RunId = "base", SetName = "original",
        BackupType = BackupTypes.Full, Status = RunStatuses.Success, StartedAt = When, FinishedAt = When,
        FileCount = 1, SetFileCount = 1, SetBytes = 1,
        Sources = [new() { Id = "docs", Path = "/home/source", Target = "data" }],
    };

    private (StoredSet Set, RecoveryReceipt Item) Folder(SetManifestHeader header, params ManifestFile[] files)
    {
        byte[] manifest = Manifest(header, files);
        string path = _temp.Combine(header.RunId);
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, SetManifest.FileName), manifest);
        using var stream = new MemoryStream(manifest);
        return (new StoredSet(path, SetManifest.ReadHeader(stream)), Receipt(header, manifest));
    }

    private static RecoveryReceipt Receipt(SetManifestHeader header, byte[] manifest) =>
        new(header.TaskId, header.RunId, "store", header.SetName, "folder", Convert.ToHexString(SHA256.HashData(manifest)),
            header.PreviousRunId ?? header.ParentFullRunId);

    private static byte[] Manifest(SetManifestHeader header, ManifestFile[] files)
    {
        using var stream = new MemoryStream();
        SetManifest.Write(stream, header, files);
        return stream.ToArray();
    }
}
