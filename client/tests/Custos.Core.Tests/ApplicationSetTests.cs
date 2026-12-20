using System.Security.Cryptography;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class ApplicationSetTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly TestPlatform _platform = new();
    private readonly TestLog _log = new();
    private readonly FakeDbClient _db = new(DbEngines.MySql);
    private readonly TaskDefinition _task;
    private readonly Dictionary<string, string> _paths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ApplicationSetTests()
    {
        _temp.WriteFile("site/.config", "alpha", DateTime.UtcNow);
        _temp.WriteFile("site/index.tmp", "beta", DateTime.UtcNow);
        Directory.CreateDirectory(_temp.Combine("site", "empty"));
        _paths.Add(_temp.Combine("site"), SourceKinds.Folder);
        _paths.Add(_temp.Combine("site", ".config"), SourceKinds.File);
        _paths.Add(_temp.Combine("site", "empty"), SourceKinds.Folder);
        _db.Databases.AddRange(["shop", "other"]);
        _platform.SourceVolumes = _ => [new SourceMount("/", "local", "first")];
        _platform.DbClients = (_, _) => _db;
        _task = new TaskDefinition
        {
            Name = "Application",
            Application = new ApplicationReference("wordpress", new string('A', 64)) { CredentialId = "local-id" },
            BackupType = BackupTypes.Full,
            Sources = [new TaskSource { Path = _temp.Combine("site") }],
            Destinations = [new TaskDestination { Path = _temp.Combine("backup") }],
            Filters = new TaskFilters { Exclude = [], SkipSystem = false, SkipTemp = false },
            DbServers = [new TaskDatabaseServer { BinDir = _temp.Path, AllDatabases = false, Include = ["shop"] }],
            Vss = new VssOptions { Enabled = false },
            Copy = new CopyOptions { ReadRetries = 0 },
            Archive = new ArchiveOptions { Format = ArchiveFormats.None },
        };
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Every_destination_is_verified_and_can_be_restored_independently()
    {
        _task.Destinations.Add(new TaskDestination { Path = _temp.Combine("second") });
        var result = Backup();
        Assert.True(result.Status == RunStatuses.Success, Log());
        Assert.Equal(2, result.ApplicationManifests.Count);
        Assert.Equal(2, result.Verify.Checks.Count);
        Assert.All(result.Verify.Checks, item => Assert.True(item.Ok));
        Assert.Equal(["shop", null], _db.Dumped);
        foreach (var destination in _task.Destinations)
        {
            var set = Assert.Single(SetCatalog.Scan(destination.Path, _task.Id));
            Assert.Equal(_task.Application! with { CredentialId = null }, set.Header.Application);
            string manifest = Path.Combine(set.Location, SetManifest.FileName);
            Assert.DoesNotContain("local-id", File.ReadAllText(manifest), StringComparison.Ordinal);
            string hash = result.ApplicationManifests[destination.Id];
            Assert.Equal(SetManifest.ToHex(SHA256.HashData(File.ReadAllBytes(manifest))), hash);
            Assert.Equal("verified", Check(set.Location, hash));
            Assert.Equal("verified", Check(set.Location));

            string restored = _temp.Combine("restored", destination.Id);
            var restore = new RestoreEngine(_log).Run(new RestoreRequest
            {
                Sets = [set],
                Set = set,
                TargetFolder = restored,
                Access = new ArchiveAccess(_platform.Archives, null),
            }, Token);
            Assert.True(restore.Status == RunStatuses.Success, Log());
            Assert.Equal("alpha", File.ReadAllText(Path.Combine(restored, "site", ".config")));
            Assert.Equal("beta", File.ReadAllText(Path.Combine(restored, "site", "index.tmp")));
            Assert.Equal(_db.Sql("shop"), File.ReadAllText(Path.Combine(restored, "db", "mysql", "shop.sql")));
            Assert.Equal(_db.Sql("_users"), File.ReadAllText(Path.Combine(restored, "db", "mysql", "_users.sql")));
            File.Delete(Path.Combine(set.Location, "db", "mysql", "_users.sql"));
            Assert.Equal("incomplete", Check(set.Location, hash));
        }
    }

    [Theory]
    [InlineData("data")]
    [InlineData("dump")]
    [InlineData("directory")]
    [InlineData("link")]
    [InlineData("pending")]
    [InlineData("marker")]
    [InlineData("chain")]
    [InlineData("skipped")]
    [InlineData("users")]
    [InlineData("unknown")]
    [InlineData("end-line")]
    [InlineData("manifest")]
    public void A_missing_damaged_or_unrelated_component_is_not_verified(string damage)
    {
        var result = Backup();
        Assert.True(result.Status == RunStatuses.Success, Log());
        string root = Assert.Single(SetCatalog.Scan(_task.Destinations[0].Path, _task.Id)).Location;
        string digest = Assert.Single(result.ApplicationManifests).Value;
        string file = Path.Combine(root, "site", ".config");
        string manifest = Path.Combine(root, SetManifest.FileName);
        string code = "incomplete";
        switch (damage)
        {
            case "data": File.WriteAllText(file, "ALPHA"); break;
            case "directory": Directory.Delete(Path.Combine(root, "site", "empty")); break;
            case "dump": File.Delete(Path.Combine(root, "db", "mysql", "shop.sql")); break;
            case "pending": File.WriteAllText(Path.Combine(root, UnfinishedMarker.FileName), "{}"); break;
            case "link":
                File.Delete(file);
                File.CreateSymbolicLink(file, _temp.Combine("site", ".config"));
                break;
            case "manifest": File.Delete(manifest); break;
            default:
                var bytes = File.ReadAllBytes(manifest);
                var header = SetManifest.ReadHeader(new MemoryStream(bytes));
                var files = SetManifest.ReadFiles(new MemoryStream(bytes));
                switch (damage)
                {
                    case "marker": header.Application = null; code = "unknown"; break;
                    case "chain": header.PreviousRunId = "previous"; break;
                    case "skipped": files[0] = files[0] with { InSet = false }; break;
                    case "users": header.Databases.RemoveAll(d => d.IsUsers); break;
                    case "unknown": header.Databases[0].Ok = null; break;
                    case "end-line":
                        var dump = header.Databases[0];
                        string path = Path.Combine(root, dump.File!);
                        string text = File.ReadAllText(path).Replace("Dump completed", "Dump truncated", StringComparison.Ordinal);
                        File.WriteAllText(path, text);
                        dump.Sha256 = SetManifest.ToHex(SHA256.HashData(File.ReadAllBytes(path)));
                        break;
                }
                using (var output = File.Create(manifest))
                {
                    SetManifest.Write(output, header, files);
                }
                break;
        }
        Assert.Equal(code, Check(root));
        Assert.NotEqual("verified", Check(root, digest));
    }

    [Fact]
    public void An_independent_digest_detects_a_coherent_substitution_and_a_different_plan_or_task_is_rejected()
    {
        var result = Backup();
        Assert.True(result.Status == RunStatuses.Success, Log());
        var set = Assert.Single(SetCatalog.Scan(_task.Destinations[0].Path, _task.Id));
        string root = set.Location;
        string hash = Assert.Single(result.ApplicationManifests).Value;
        Assert.Equal("missing", Check(_temp.Combine("absent"), hash));
        Assert.Equal("mismatch", ApplicationSetCheck.Check(root, "different", _task.Application!, hash, Token));
        Assert.Equal("mismatch", ApplicationSetCheck.Check(root, _task.Id, _task.Application! with { PlanId = new string('C', 64) }, hash, Token));
        Assert.Throws<OperationCanceledException>(() => ApplicationSetCheck.Check(root, _task.Id, _task.Application!, hash, new CancellationToken(true)));

        var (header, files) = SetCatalog.ReadManifest(set, null);
        int i = files.FindIndex(f => f.Path == "site/.config");
        string changed = Path.Combine(root, files[i].Path);
        File.WriteAllText(changed, "12345");
        files[i] = files[i] with { Sha256 = SetManifest.ToHex(SHA256.HashData(File.ReadAllBytes(changed))) };
        using (var output = File.Create(Path.Combine(root, SetManifest.FileName)))
        {
            SetManifest.Write(output, header, files);
        }
        Assert.Equal("verified", Check(root));
        Assert.Equal("mismatch", Check(root, hash));
    }

    [Theory]
    [InlineData("dump")]
    [InlineData("users")]
    [InlineData("filter")]
    [InlineData("missing")]
    [InlineData("required-file")]
    [InlineData("required-folder")]
    [InlineData("source-remounted")]
    [InlineData("destination-remounted")]
    [InlineData("non-atomic")]
    [InlineData("database-name")]
    [InlineData("link")]
    [InlineData("wrong-link")]
    [InlineData("archive")]
    [InlineData("incremental")]
    [InlineData("all")]
    public void An_incomplete_application_is_never_published(string failure)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux application sets");
        switch (failure)
        {
            case "dump": _db.Broken.Add("shop"); break;
            case "users": _db.Refused.Add("_users"); break;
            case "filter": _task.Filters.SkipHidden = true; break;
            case "missing":
                _paths.Add(_temp.Combine("absent"), SourceKinds.Folder);
                _task.Sources.Add(new TaskSource { Path = _temp.Combine("absent") });
                break;
            case "required-file": File.Delete(_temp.Combine("site", ".config")); break;
            case "required-folder": Directory.Delete(_temp.Combine("site", "empty")); break;
            case "source-remounted":
            case "destination-remounted":
                var replaced = failure == "source-remounted" ? _task.Sources[0].Path : _task.Destinations[0].Path;
                _platform.SourceVolumes = path => [new SourceMount("/", "local", path == replaced ? "second" : "first")];
                break;
            case "non-atomic": _platform.FolderRenames = false; break;
            case "database-name": _db.Databases[0] = "SHOP"; break;
            case "link": File.CreateSymbolicLink(_temp.Combine("site", "copy"), _temp.Combine("site", ".config")); break;
            case "wrong-link": AddLink(); _links[_temp.Combine("site", "uploads")] = _temp.Combine("site"); break;
            case "archive": _task.Archive.Format = ArchiveFormats.Zip; break;
            case "incremental": _task.BackupType = BackupTypes.Incremental; break;
            case "all": _task.DbServers[0].AllDatabases = true; break;
        }
        var result = Backup();
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(result.ApplicationManifests);
        string root = _task.Destinations[0].Path;
        Assert.True(!Directory.Exists(root) || !Directory.EnumerateDirectories(root).Any(), Log());
    }

    [Fact]
    public void An_approved_directory_link_is_skipped_when_its_actual_data_is_a_source()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux application sets");
        AddLink();
        var result = Backup();
        Assert.True(result.Status == RunStatuses.Success, Log());
        var set = Assert.Single(SetCatalog.Scan(_task.Destinations[0].Path, _task.Id));
        Assert.Equal("verified", Check(set.Location, Assert.Single(result.ApplicationManifests).Value));
        Assert.Equal("data", File.ReadAllText(Path.Combine(set.Location, "media", "image")));
        Assert.False(Directory.Exists(Path.Combine(set.Location, "site", "uploads")));
    }

    [Fact]
    public void A_file_that_vanished_after_the_scan_aborts_even_if_not_a_plan_root()
    {
        bool removed = false;
        var result = Backup(progress =>
        {
            if (!removed && progress.Phase == BackupPhases.Copy)
            {
                File.Delete(_temp.Combine("site", "index.tmp"));
                removed = true;
            }
        });
        Assert.True(removed, Log());
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(result.ApplicationManifests);
        Assert.Empty(Directory.EnumerateDirectories(_task.Destinations[0].Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_volume_changed_during_copy_cannot_publish_the_set(bool source)
    {
        bool switched = false;
        string replaced = source ? _task.Sources[0].Path : _task.Destinations[0].Path;
        _platform.SourceVolumes = path => [new SourceMount("/", "local", switched && path == replaced ? "second" : "first")];
        var result = Backup(progress => switched |= progress.Phase == BackupPhases.Copy);
        Assert.True(switched, Log());
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(result.ApplicationManifests);
        Assert.Empty(SetCatalog.Scan(_task.Destinations[0].Path, _task.Id));
    }

    [Fact]
    public void One_failed_destination_does_not_invalidate_the_other_copy()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux application sets");
        var bad = new TaskDestination { Path = _temp.Combine("redirect") };
        Directory.CreateSymbolicLink(bad.Path, _temp.Combine("site"));
        _task.Destinations.Add(bad);
        var result = Backup();
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.False(result.ApplicationManifests.ContainsKey(bad.Id));
        string hash = Assert.Single(result.ApplicationManifests).Value;
        var set = Assert.Single(SetCatalog.Scan(_task.Destinations[0].Path, _task.Id));
        Assert.Equal("verified", Check(set.Location, hash));
    }

    private void AddLink()
    {
        string link = _temp.Combine("site", "uploads");
        string target = _temp.Combine("media");
        _temp.WriteFile("media/image", "data", DateTime.UtcNow);
        Directory.CreateSymbolicLink(link, target);
        _links.Add(link, target);
        _paths.Add(target, SourceKinds.Folder);
        _task.Sources.Add(new TaskSource { Path = target });
    }

    private string Check(string root, string? digest = null) => digest is null
        ? ApplicationSetCheck.Check(root, _task.Id, _task.Application!, Token)
        : ApplicationSetCheck.Check(root, _task.Id, _task.Application!, digest, Token);

    private string Log() => string.Join(Environment.NewLine, _log.Lines.Select(line => line.Message));

    [Theory]
    [InlineData("missing")]
    [InlineData("path")]
    [InlineData("identity")]
    [InlineData("endpoint")]
    [InlineData("extra")]
    [InlineData("order")]
    public void The_writer_refuses_an_unapproved_target_before_opening_any_store(string change)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && !CustosEdition.IsLegacy, "Linux application sets");
        _task.Destinations.Add(new TaskDestination { Path = _temp.Combine("second") });
        var approved = Assert.IsType<ApplicationTargets>(ApplicationTargets.FromLocal(_task.Destinations));
        var target = _task.Destinations[0];
        switch (change)
        {
            case "path": target.Path = _temp.Combine("other"); break;
            case "identity": target.Id = Guid.NewGuid().ToString(); break;
            case "endpoint": target.Endpoint = "https://example.invalid"; break;
            case "extra": _task.Destinations.Add(new TaskDestination { Path = _temp.Combine("other") }); break;
            case "order": _task.Destinations.Reverse(); break;
        }
        var result = Backup(approved: approved, omitTargets: change == "missing");
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Empty(result.ApplicationManifests);
        Assert.Empty(_db.Dumped);
        foreach (string path in new[] { "backup", "second", "other" })
        {
            Assert.False(Directory.Exists(_temp.Combine(path)));
        }
    }

    private BackupResult Backup(Action<BackupProgress>? progress = null, ApplicationTargets? approved = null, bool omitTargets = false)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && !CustosEdition.IsLegacy, "Linux application sets");
        using var pause = new PauseGate();
        return new BackupEngine(_platform, new MemoryFileStateStore(), _log, progress).Run(new BackupRequest
        {
            Task = _task,
            RunId = Guid.NewGuid().ToString(),
            Trigger = RunTriggers.Manual,
            StartedAt = DateTimeOffset.UtcNow,
            ApplicationLinks = _links,
            ApprovedTargets = omitTargets ? null : approved ?? ApplicationTargets.FromLocal(_task.Destinations),
            ApplicationPaths = _paths,
            ApplicationMounts = _task.Sources.Select(s => s.Path).Concat(_task.Destinations.Select(d => d.Path))
                .ToDictionary(path => path, IReadOnlyList<SourceMount> (_) => [new SourceMount("/", "local", "first")], StringComparer.Ordinal),
        }, pause, Token);
    }
}
