using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Remote;

namespace Custos.Core.Tests;

public sealed class SnapshotReplayTests : IDisposable
{
    private static readonly DateTimeOffset Stamp = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000);
    private static readonly string FileHash = SetManifest.ToHex(SHA256.HashData("marker"u8));
    private readonly TempFolder _temp = new();
    private readonly ArchiveAccess _access = new(new TestPlatform().Archives, null);

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Extra_zero_padding_preserves_every_member_but_invalidates_the_tar(bool zip)
    {
        var original = Tar();
        byte[] padded = [.. original, .. new byte[512]];
        var set = Store(padded, zip, SetManifest.ToHex(SHA256.HashData(original)));
        Assert.NotNull(Verify(set, padded));
        AssertRejected(set);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pilot_without_tar_hash_still_requires_matching_metadata_and_content(bool changedMode)
    {
        var tar = changedMode ? Tar(executable: true) : Tar(content: "MARKER");
        var set = Store(tar, zip: false, digest: null);
        Assert.NotNull(Verify(set, tar));
        AssertRejected(set);
    }

    [Fact]
    public void Even_a_matching_digest_cannot_authorize_an_incomplete_tar()
    {
        var tar = Tar()[..^512];
        var set = Store(tar, zip: false, digest: SetManifest.ToHex(SHA256.HashData(tar)));
        Assert.NotNull(Verify(set, tar));
        AssertRejected(set);
    }

    [Fact]
    public void New_link_targets_preserve_distinct_raw_bytes_while_pilot_manifests_use_display_names()
    {
        byte[] raw = [0xff];
        var link = new TarMember
        {
            Type = '2', Name = "site/link"u8.ToArray(), Link = raw, Size = 0, MTimeTicks = 0,
            Mode = "777", Uid = 0, Gid = 0, User = "test", Group = "test",
        };
        var header = new SetManifestHeader
        {
            SourceKind = SourceKinds.Ssh, BackupType = BackupTypes.Full,
            Remote = new ManifestRemote { SnapshotMount = "/srv", Roots = ["/site"] },
        };
        SnapshotReplay Replay(string target) => SnapshotReplay.ForStored(header, header,
        [
            new("/site", 0, DateTime.UnixEpoch, true, null) { Posix = new("d", "755", 0, 0, "test", "test", null, DateTime.UnixEpoch) },
            new("/site/link", 0, DateTime.UnixEpoch, true, null) { Posix = new("l", "777", 0, 0, "test", "test", target, DateTime.UnixEpoch) },
        ])!;

        Replay(RemotePath.Display(raw)).Check(link);
        header.Remote.SnapshotTarSha256 = FileHash;
        Replay(RemotePath.Key(raw)).Check(link);
        Assert.Throws<InvalidDataException>(() => Replay(RemotePath.Display(raw)).Check(link));
        Assert.Throws<InvalidDataException>(() => Replay(RemotePath.Key(new byte[] { 0xfe })).Check(link));
    }

    [Fact]
    public void Pilot_without_tar_hash_is_restorable_when_the_inventory_matches()
    {
        var tar = Tar();
        var set = Store(tar, zip: false, digest: null);
        Assert.Null(Verify(set, tar));
        var result = Restore(set);
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal(1, result.FilesRestored);
        using var input = File.OpenRead(_temp.Combine("restored", "site.tar"));
        using var reader = new TarReader(input);
        Assert.Equal(TarEntryType.Directory, reader.GetNextEntry()!.EntryType);
        var entry = reader.GetNextEntry()!;
        Assert.Equal("site/record", entry.Name);
        using var text = new StreamReader(entry.DataStream!);
        Assert.Equal("marker", text.ReadToEnd());
    }

    [Fact]
    public void Replacing_a_catalogued_snapshot_with_a_pilot_or_v1_manifest_is_refused()
    {
        var tar = Tar();
        var set = Store(tar, zip: false, digest: SetManifest.ToHex(SHA256.HashData(tar)));
        var manifest = SetCatalog.ReadManifest(set, _access);
        var remote = manifest.Header.Remote!;
        remote.SnapshotMethod = null;
        remote.SnapshotTarSha256 = null;
        Assert.Throws<InvalidDataException>(() => SnapshotReplay.ForStored(set.Header, manifest.Header, manifest.Files));
        remote.SnapshotMount = null;
        using (var stream = File.Create(Path.Combine(set.Location, SetManifest.FileName)))
        {
            SetManifest.Write(stream, manifest.Header, manifest.Files);
        }
        Assert.Throws<InvalidDataException>(() => Restore(set));
        Assert.False(Directory.Exists(_temp.Combine("restored")));
    }

    private void AssertRejected(StoredSet set)
    {
        string previous = _temp.WriteFile("restored/site.tar", "old", Stamp.UtcDateTime);
        var result = Restore(set);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(0, result.FilesRestored);
        Assert.Equal(0, result.Bytes);
        Assert.Equal(previous, Assert.Single(Directory.GetFiles(_temp.Combine("restored"))));
        Assert.Equal("old", File.ReadAllText(previous));
    }

    private RestoreResult Restore(StoredSet set) => new RestoreEngine(new TestLog()).Run(new RestoreRequest
    {
        Sets = [set], Set = set, Access = _access, TargetFolder = _temp.Combine("restored"), Existing = RestoreExisting.Overwrite,
    }, TestContext.Current.CancellationToken);

    private string? Verify(StoredSet set, byte[] tar)
    {
        var manifest = SetCatalog.ReadManifest(set, _access);
        var policy = SnapshotReplay.ForStored(set.Header, manifest.Header, manifest.Files);
        Assert.NotNull(policy);
        using var check = new TarCheckStream(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/site/record"] = FileHash,
        }, policy, TestContext.Current.CancellationToken);
        check.Write(tar.AsSpan(0, 123));
        check.Write(tar.AsSpan(123));
        return check.Finish();
    }

    private StoredSet Store(byte[] tar, bool zip, string? digest)
    {
        var header = new SetManifestHeader
        {
            TaskId = "task", RunId = "run", SetName = "copy", BackupType = BackupTypes.Full, Status = RunStatuses.Success,
            StartedAt = Stamp, FinishedAt = Stamp, SourceKind = SourceKinds.Ssh, FileCount = 1, SetFileCount = 1, SetBytes = 6,
            Remote = new ManifestRemote
            {
                SnapshotMount = "/srv", SnapshotTarSha256 = digest, SnapshotMethod = digest is null ? null : "lvm", Roots = ["/site"],
            },
        };
        ManifestFile[] files =
        [
            new("/site", 0, Stamp.UtcDateTime, true, null) { Posix = new("d", "755", 0, 0, "test", "test", null, DateTime.UnixEpoch) },
            new("/site/record", 6, Stamp.UtcDateTime, true, FileHash) { Posix = new("f", "644", 0, 0, "test", "test", null, DateTime.UnixEpoch) },
        ];
        string root = Directory.CreateDirectory(_temp.Combine("sets")).FullName;
        if (zip)
        {
            using var archive = ZipFile.Open(Path.Combine(root, "copy.zip"), ZipArchiveMode.Create);
            using (var output = archive.CreateEntry(BackupEngine.RemoteTarName).Open())
            {
                output.Write(tar);
            }
            using var stream = archive.CreateEntry(SetManifest.FileName).Open();
            SetManifest.Write(stream, header, files);
        }
        else
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "copy")).FullName;
            File.WriteAllBytes(Path.Combine(folder, BackupEngine.RemoteTarName), tar);
            using var stream = File.Create(Path.Combine(folder, SetManifest.FileName));
            SetManifest.Write(stream, header, files);
        }
        return Assert.Single(SetCatalog.Scan(root, header.TaskId, _access));
    }

    private static byte[] Tar(bool executable = false, string content = "marker")
    {
        using var output = new MemoryStream();
        using var data = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        using (var writer = new TarWriter(output, TarEntryFormat.Ustar, leaveOpen: true))
        {
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "site/")
            {
                Mode = (UnixFileMode)493, ModificationTime = Stamp, UserName = "test", GroupName = "test",
            });
            writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "site/record")
            {
                Mode = (UnixFileMode)(executable ? 493 : 420), ModificationTime = Stamp, UserName = "test", GroupName = "test",
                DataStream = data,
            });
        }
        return output.ToArray();
    }
}
