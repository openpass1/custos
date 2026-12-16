using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Core.Remote;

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

    [Fact]
    public void Skipping_an_existing_tar_does_not_skip_integrity_checks_or_replace_its_data()
    {
        var set = Store(false, true, "wrong-hash");
        string first = _temp.WriteFile("restore/west-docs.tar", "old1", Stamp.UtcDateTime);
        string second = _temp.WriteFile("restore/west-docs-2.tar", "old2", Stamp.UtcDateTime);
        var result = Restore(set, RestoreExisting.Skip);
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

    private static string? Receive(byte[] tar)
    {
        string id = Guid.NewGuid().ToString("N");
        using var peer = new SnapshotSessionTests.Peer { Bytes = SnapshotSessionTests.FrameTar(id, tar) };
        using var stream = new RemoteStream(peer.Start(SnapshotWire.Command, Token), 1_000_000);
        var roots = Roots.ToArray();
        var excludes = Masks.ToArray();
        using var reader = new SnapshotReceiver.Reader(stream, roots, excludes, SnapshotWire.BoundHash(id, SnapshotSessionTests.TestPolicy),
            tar.Length, null, Token);
        roots[0] = "other";
        excludes[0] = "west/docs/*";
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

    private RestoreResult Restore(StoredSet set, RestoreExisting existing = RestoreExisting.Overwrite) => new RestoreEngine(new TestLog()).Run(new RestoreRequest
    {
        Sets = [set], Set = set, Access = _access, TargetFolder = _temp.Combine("restore"), Existing = existing,
    }, Token);

    private StoredSet Store(bool zip, bool databases, string? damage = null)
    {
        byte[] tar = Tar(Members);
        var header = new SetManifestHeader
        {
            TaskId = "task", RunId = "run", SetName = "copy", BackupType = BackupTypes.Full, Status = RunStatuses.Success,
            StartedAt = Stamp, FinishedAt = Stamp, SourceKind = SourceKinds.Ssh, FileCount = 2, SetFileCount = 2, SetBytes = 12,
            Remote = new ManifestRemote
            {
                Host = "local", HelperVersion = "2.2", SnapshotMount = "/srv", SnapshotTarSha256 = Hash(tar), SnapshotMethod = "lvm",
                Roots = [.. Roots.Select(name => "/" + name)], SnapshotExcludes = [.. Masks], SnapshotDatabaseCount = databases ? 2 : 0,
                SnapshotWindow = databases ? Capture : null, DatabaseWindow = databases ? Dumps : null,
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
            foreach (string name in new[] { "Офис", "База" })
            {
                string path = $"db/postgresql/{DbTools.FileName(name, used)}.sql";
                bool second = name == "База";
                var data = Encoding.UTF8.GetBytes($"-- {name}\n" + (second && damage == "truncated" ? "" : "-- PostgreSQL database dump complete\n--\n"));
                header.Databases.Add(new ManifestDatabase
                {
                    Engine = "postgresql", Name = name, File = path, Server = "local", Bytes = data.Length, Ok = true, Sha256 = Hash(data),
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
}
