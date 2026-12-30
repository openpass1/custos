using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class RecoveryEngineTests : IDisposable
{
    private const string Sql = "-- test\n-- Dump completed on 2026-12-29\n";
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new(physicalRoot: true);
    private readonly TestLog _log = new();
    private readonly TestPlatform _platform = new();
    private readonly List<StoredSet> _sets = [];
    private readonly RecoveryBundle _receipt = new(1, []);
    private readonly string _target;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public RecoveryEngineTests() => _target = Directory.CreateDirectory(_temp.Combine("restore")).FullName;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Reopening_a_share_does_not_change_the_restore_selection()
    {
        var first = Share("mount-1");
        var second = Share("mount-2");
        Assert.Equal("//host/share/backups", first.RestoreLocation(first.Root));
        string location = first.RestoreLocation(Path.Combine(first.Root, "copy.zip"));
        Assert.Equal("//host/share/backups/copy.zip", location);
        Assert.Equal(location, second.RestoreLocation(Path.Combine(second.Root, "copy.zip")));
        Assert.NotEqual(location, second.RestoreLocation(Path.Combine(second.Root, "other.zip")));
        Assert.Equal(_target, new LocalStore(_target).RestoreLocation(_target));

        LocalStore Share(string name) => new(Path.Combine(_temp.Combine(name), "backups"), DestinationKinds.Unc)
        {
            ExpectedVolumeRoot = _temp.Combine(name),
            NetworkLocation = @"\\host\share\backups",
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Preview_and_run_use_the_same_verified_chain_including_inherited_files_and_dumps(bool archive)
    {
        AddSet(archive);
        AddSet(!archive, sql: Sql);
        var engine = new RestoreEngine(_log);
        var request = Request(_target);
        var plan = engine.Preview(request, Token);
        Assert.True(plan.ManifestVerified);
        Assert.Equal(2, plan.FilesSelected);
        Assert.Equal(0, plan.Conflicts);
        Assert.Equal(0, plan.FilesSkipped);
        Assert.False(plan.SourceIncomplete);
        Assert.Equal(["full", "next"], plan.Chain.Select(set => set.Header.SetName).ToArray());
        var example = Assert.Single(plan.Examples, example => example.SetName == "full");
        Assert.Equal(Path.Combine(_target, "docs", "a.txt"), example.Destination);
        var dump = Assert.Single(plan.Dumps);
        Assert.Equal(DbEngines.MySql, dump.Engine);
        Assert.Equal(Path.Combine(_target, "db", "orders.sql"), dump.Destination);
        Assert.Empty(Directory.GetFileSystemEntries(_target));
        Assert.Empty(_log.Lines);

        // A displayed header is a detached view, not authority to redirect a later restore.
        plan.Header.Databases[0].File = "../outside.sql";
        var result = engine.Run(request, Token);
        Assert.Equal(RunStatuses.Success, result.Status);
        Assert.Equal(3, result.FilesRestored);
        Assert.Equal("alpha", File.ReadAllText(example.Destination));
        Assert.Equal("bravo", File.ReadAllText(Path.Combine(_target, "docs", "b.txt")));
        Assert.Equal(Sql, File.ReadAllText(dump.Destination!));
        Assert.True(File.Exists(Path.Combine(_target, "db", "README.txt")));
        Assert.False(File.Exists(_temp.Combine("outside.sql")));
    }

    [Fact]
    public void Each_manifest_is_read_once_per_operation_and_a_changed_predecessor_blocks_all_writes()
    {
        AddSet(false);
        AddSet(false);
        int reads = 0;
        using var store = new LocalStore(_temp.Combine("media"))
        {
            OpenConfinedFile = path =>
            {
                if (Path.GetFileName(path) == SetManifest.FileName)
                {
                    reads++;
                }
                return File.OpenRead(path);
            },
        };
        var request = Request(_target, store: store);
        var engine = new RestoreEngine(_log);
        Assert.True(engine.Preview(request, Token).ManifestVerified);
        Assert.Equal(2, reads);
        File.AppendAllText(Path.Combine(_sets[0].Location, SetManifest.FileName), " ");
        Assert.Throws<InvalidDataException>(() => engine.Run(request, Token));
        Assert.Equal(3, reads);
        Assert.Empty(Directory.GetFileSystemEntries(_target));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Valid_manifests_do_not_publish_replaced_bytes_or_issue_a_success_guide(bool archive, bool dump)
    {
        AddSet(archive, sql: Sql);
        var engine = new RestoreEngine(_log);
        var request = Request(_target);
        Assert.True(engine.Preview(request, Token).ManifestVerified);
        string name = dump ? "db/orders.sql" : "docs/a.txt";
        byte[] changed = Encoding.UTF8.GetBytes(dump ? Sql.Replace("test", "edit", StringComparison.Ordinal) : "alter");
        if (archive)
        {
            using var zip = ZipFile.Open(_sets[0].Location, ZipArchiveMode.Update);
            zip.GetEntry(name)!.Delete();
            using var output = zip.CreateEntry(name).Open();
            output.Write(changed);
        }
        else
        {
            File.WriteAllBytes(Path.Combine(_sets[0].Location, name), changed);
        }

        var result = engine.Run(request, Token);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.True(result.SourceIncomplete);
        Assert.False(File.Exists(Path.Combine(_target, name)));
        Assert.False(File.Exists(Path.Combine(_target, "db", "README.txt")));
        Assert.Empty(Directory.GetFiles(_target, "*" + BackupEngine.TempSuffix, SearchOption.AllDirectories));
    }

    [Fact]
    public void Even_a_matching_digest_cannot_publish_sql_without_the_completion_marker()
    {
        AddSet(false, sql: "SELECT 1;\n");
        var result = new RestoreEngine(_log).Run(Request(_target), Token);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.True(result.SourceIncomplete);
        Assert.Empty(Directory.GetFiles(Path.Combine(_target, "db")));
    }

    [Theory]
    [InlineData(false, "orders.incomplete.sql")]
    [InlineData(null, "orders.sql")]
    public void Ordinary_preview_distinguishes_partial_and_unconfirmed_dumps(bool? complete, string name)
    {
        AddSet(false, sql: complete is false ? "truncated" : Sql, complete: complete);
        var engine = new RestoreEngine(_log);
        var request = Request(_target, trusted: false);
        var dump = Assert.Single(engine.Preview(request, Token).Dumps);
        Assert.Equal(complete, dump.Complete);
        Assert.Equal(Path.Combine(_target, "db", name), dump.Destination);
        Assert.Empty(Directory.GetFileSystemEntries(_target));
        Assert.Throws<InvalidDataException>(() => engine.Preview(Request(_target), Token));
        var result = engine.Run(request, Token);
        Assert.Equal(complete is false ? RunStatuses.Warning : RunStatuses.Success, result.Status);
        Assert.True(File.Exists(dump.Destination));
    }

    [Fact]
    public void A_receipt_never_allows_the_original_location_overwrite_a_separate_dump_folder_or_ambiguous_runs()
    {
        AddSet(false);
        var engine = new RestoreEngine(_log);
        void Reject(RestoreRequest request)
        {
            Assert.Throws<InvalidDataException>(() => engine.Preview(request, Token));
            Assert.Throws<InvalidDataException>(() => engine.Run(request, Token));
        }
        Reject(Request(null));
        Reject(Request("relative"));
        Reject(Request(_temp.Combine("unknown")));
        Reject(Request(_target, mode: RestoreExisting.OverwriteOlder));
        Reject(Request(_target, mode: RestoreExisting.Overwrite));
        Reject(Request(_target, dumps: _target));
        Reject(Request(_target, application: "unrelated"));
        _sets.Add(_sets[0] with { Location = _temp.Combine("ambiguous") });
        Reject(Request(_target));
        _sets.RemoveAt(1);
        Assert.Empty(Directory.GetFileSystemEntries(_target));
        string file = _temp.WriteFile("restore/existing.txt", "keep", Start.UtcDateTime);
        Reject(Request(_target));
        Assert.Equal("keep", File.ReadAllText(file));
        Assert.Single(Directory.GetFileSystemEntries(_target));
    }

    [Fact]
    public void The_destination_can_be_a_sibling_but_never_a_subfolder_of_a_set()
    {
        AddSet(false);
        var engine = new RestoreEngine(_log);
        using var store = new LocalStore(_temp.Combine("media"));
        string inSet = Directory.CreateDirectory(Path.Combine(_sets[0].Location, "restore")).FullName + Path.DirectorySeparatorChar;
        Assert.Throws<InvalidDataException>(() => engine.Preview(Request(inSet, store: store), Token));
        Assert.Throws<InvalidDataException>(() => engine.Run(Request(inSet, store: store), Token));
        Assert.Throws<InvalidDataException>(() => engine.Run(Request(inSet), Token));
        Assert.Empty(Directory.GetFileSystemEntries(inSet));
        string sibling = Directory.CreateDirectory(_temp.Combine("media", "full-restored")).FullName + Path.DirectorySeparatorChar;
        var request = Request(sibling, store: store);
        Assert.True(engine.Preview(request, Token).ManifestVerified);
        Assert.Equal(RunStatuses.Success, engine.Run(request, Token).Status);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(sibling, "docs", "a.txt")));
    }

    [Fact]
    public void A_file_created_after_the_empty_target_check_is_not_overwritten_or_counted_as_success()
    {
        AddSet(false);
        string? local = null;
        var engine = new RestoreEngine(_log, _ =>
        {
            local ??= _temp.WriteFile("restore/docs/a.txt", "keep", Start.UtcDateTime);
        });
        var result = engine.Run(Request(_target), Token);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(1, result.FilesSkipped);
        Assert.Equal("keep", File.ReadAllText(local!));
    }

    [Fact]
    public void Preview_reports_local_skips_and_blocked_names_without_opening_a_writer()
    {
        AddSet(false, sql: Sql, more: 12);
        var engine = new RestoreEngine(_log);
        string existing = _temp.WriteFile("restore/docs/a.txt", "keep", Start.UtcDateTime);
        Directory.CreateDirectory(_temp.Combine("restore", "docs", "extra-1.txt"));
        string dump = _temp.WriteFile("restore/db/orders.sql", "keep", Start.UtcDateTime);
        var plan = engine.Preview(Request(_target, trusted: false), Token);
        Assert.False(plan.ManifestVerified);
        Assert.Equal(13, plan.FilesSelected);
        Assert.Equal(1, plan.FilesSkipped);
        Assert.Equal(1, plan.Conflicts);
        Assert.False(plan.SourceIncomplete);
        Assert.Equal(10, plan.Examples.Count);
        Assert.True(Assert.Single(plan.Dumps).Skipped);
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.Equal("keep", File.ReadAllText(dump));
        Assert.Equal(2, Directory.GetFiles(_target, "*", SearchOption.AllDirectories).Length);
        Assert.Empty(_log.Lines);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Preview_does_not_visit_an_original_share_named_in_a_manifest(bool missingVersion)
    {
        AddSet(false);
        AddSet(false, source: @"\\server\share\docs", firstDocument: missingVersion ? "other" : "alpha");
        var plan = new RestoreEngine(_log).Preview(Request(null, trusted: false), Token);
        Assert.Equal(2, plan.Conflicts);
        Assert.Equal(missingVersion, plan.SourceIncomplete);
        Assert.Contains(Messages.RecoveryOriginalNetwork, plan.Problems);
        Assert.Empty(plan.Examples);
        Assert.Empty(_log.Lines);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Losing_a_file_after_preview_marks_the_ordinary_restore_incomplete(bool archive, bool replaced)
    {
        AddSet(archive);
        AddSet(archive);
        var engine = new RestoreEngine(_log);
        var request = Request(_target, trusted: false);
        Assert.False(engine.Preview(request, Token).SourceIncomplete);
        const string name = "docs/a.txt";
        if (archive)
        {
            using var zip = ZipFile.Open(_sets[0].Location, ZipArchiveMode.Update);
            zip.GetEntry(name)!.Delete();
            if (replaced)
            {
                using var output = zip.CreateEntry(name).Open();
                output.Write("other"u8);
            }
        }
        else
        {
            string file = Path.Combine(_sets[0].Location, name);
            if (replaced)
            {
                File.WriteAllText(file, "other");
            }
            else
            {
                File.Delete(file);
            }
        }

        var result = engine.Run(request, Token);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(1, result.FilesFailed);
        Assert.Equal(1, result.FilesRestored);
        Assert.False(File.Exists(Path.Combine(_target, name)));
        Assert.Equal("bravo", File.ReadAllText(Path.Combine(_target, "docs", "b.txt")));
        Assert.True(result.SourceIncomplete);
    }

    [Fact]
    public void A_blocked_destination_alone_does_not_mark_the_backup_incomplete()
    {
        AddSet(false);
        Directory.CreateDirectory(Path.Combine(_target, "docs", "a.txt"));
        var result = new RestoreEngine(_log).Run(Request(_target, trusted: false), Token);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal(1, result.FilesFailed);
        Assert.False(result.SourceIncomplete);
    }

    private RestoreRequest Request(string? target, bool trusted = true, RestoreExisting mode = RestoreExisting.Skip,
        string? dumps = null, string? application = null, LocalStore? store = null) => new()
    {
        Sets = _sets, Set = _sets[^1], Access = new ArchiveAccess(_platform.Archives, null, store),
        Receipt = trusted ? _receipt : null, TargetFolder = target, DumpsFolder = dumps, Existing = mode,
        ManifestSha256 = application,
    };

    private void AddSet(bool archive, string? sql = null, int more = 0, string? source = null, bool? complete = true,
        string firstDocument = "alpha")
    {
        bool full = _sets.Count == 0;
        string name = full ? "full" : "next";
        string path = _temp.Combine("media", name + (archive ? ".zip" : ""));
        Directory.CreateDirectory(_temp.Combine("media"));
        var files = new List<ManifestFile>();
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Add(string relative, string text, bool stored)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            files.Add(new(relative, data.Length, Start.UtcDateTime, stored, Convert.ToHexString(SHA256.HashData(data))));
            if (stored)
            {
                payloads.Add(relative, data);
            }
        }
        Add("docs/a.txt", firstDocument, full);
        if (!full)
        {
            Add("docs/b.txt", "bravo", true);
        }
        for (int i = 1; i <= more; i++)
        {
            Add(FormattableString.Invariant($"docs/extra-{i}.txt"), "data", true);
        }
        var header = new SetManifestHeader
        {
            TaskId = "documents", TaskName = "Documents", SetName = name, RunId = name,
            StartedAt = Start.AddDays(_sets.Count), FinishedAt = Start.AddDays(_sets.Count).AddMinutes(1),
            BackupType = full ? BackupTypes.Full : BackupTypes.Incremental, Status = RunStatuses.Success,
            PreviousRunId = full ? null : "full", ParentFullRunId = full ? null : "full",
            ParentFullSetName = full ? null : "full", SetFileCount = payloads.Count,
            Sources = [new ManifestSource { Id = "docs", Path = source ?? _temp.Combine("source"), Target = "docs" }],
        };
        if (sql is not null)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(sql);
            payloads.Add("db/orders.sql", bytes);
            header.Databases.Add(new ManifestDatabase
            {
                Name = "orders", Engine = DbEngines.MySql, File = "db/orders.sql", Server = "local",
                Ok = complete, Bytes = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            });
        }
        header.FileCount = files.Count + header.Databases.Count;
        header.SetBytes = payloads.Values.Sum(value => value.LongLength);
        using var stream = new MemoryStream();
        SetManifest.Write(stream, header, files);
        byte[] manifest = stream.ToArray();
        payloads.Add(SetManifest.FileName, manifest);
        var set = new StoredSet(path, header);
        if (archive)
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var (member, bytes) in payloads)
            {
                using var output = zip.CreateEntry(member).Open();
                output.Write(bytes);
            }
            set = set with { Storage = SetStorage.Archive, Format = ArchiveFormats.Zip, Parts = [path] };
        }
        else
        {
            foreach (var (member, bytes) in payloads)
            {
                string destination = Path.Combine(path, member);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllBytes(destination, bytes);
            }
        }
        _sets.Add(set);
        _receipt.Sets.Add(new(header.TaskId, name, "destination", name, set.Format ?? "folder",
            Convert.ToHexString(SHA256.HashData(manifest)), header.PreviousRunId));
    }
}
