using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Custos.Tests.Unix;

// Runs inside the Linux and macOS client test processes with their actual edition selected.
public sealed class UnixFileBackupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("custos-unix-paths-").FullName;
    private readonly MemoryFileStateStore _state = new();
    private readonly Log _log = new();
    private readonly Platform _platform = new();
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_literal_backslash_and_a_nested_path_survive_a_plain_incremental_restore()
    {
        var task = NewTask();
        string source = task.Sources.Single().Path, nas = task.Destinations.Single().Path;
        File.WriteAllText(Path.Combine(source, @"one\two"), "literal");
        Directory.CreateDirectory(Path.Combine(source, "one"));
        File.WriteAllText(Path.Combine(source, "one", "two"), "nested");
        Directory.CreateDirectory(Path.Combine(source, @"empty\box."));
        Check(Run(task, 0));
        File.WriteAllText(Path.Combine(source, @"one\two"), "literal updated");
        var update = Run(task, 1);
        Check(update);
        Assert.Equal(BackupTypes.Incremental, update.BackupType);
        Assert.Equal(1, update.FilesProcessed);

        var sets = SetCatalog.Scan(nas, task.Id);
        Assert.All(sets, set => Assert.True(set.Header.HasUnixPaths));
        Assert.Equal("literal", File.ReadAllText(Path.Combine(sets[0].Location, @"one\two")));
        string destination = Path.Combine(_root, "restore");
        var result = new RestoreEngine(_log).Run(new RestoreRequest
        {
            Set = sets[^1], Sets = sets, TargetFolder = destination,
            Access = new ArchiveAccess(_platform.Archives, null),
        }, TestContext.Current.CancellationToken);
        Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);
        Assert.Equal("literal updated", File.ReadAllText(Path.Combine(destination, @"one\two")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(destination, "one", "two")));
        Assert.True(Directory.Exists(Path.Combine(destination, @"empty\box.")));
    }

    [Fact]
    public void An_insensitive_destination_receives_distinct_aliases_for_case_and_unicode_siblings()
    {
        var task = NewTask();
        task.Layout.ShortenIncompatiblePaths = true;
        string first = task.Sources[0].Path, second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        task.Sources.Add(new TaskSource { Path = second });
        // Distinct source roots also work on the default case-insensitive APFS startup volume.
        File.WriteAllText(Path.Combine(first, "Report"), "first");
        File.WriteAllText(Path.Combine(second, "report"), "second");
        File.WriteAllText(Path.Combine(first, "\u00e9"), "one accent");
        File.WriteAllText(Path.Combine(second, "e\u0301"), "another accent");
        _platform.Rules = new FilePathLimits { CaseSensitive = false, NormalizationSensitive = false };
        Check(Run(task, 0));
        var set = Assert.Single(SetCatalog.Scan(task.Destinations[0].Path, task.Id));
        var files = SetCatalog.ReadManifest(set, null).Files;
        Assert.Equal(4, files.Count);
        Assert.Equal(2, files.Count(f => f.PhysicalPath is not null));
        Assert.Equal(["another accent", "first", "one accent", "second"], files.Select(f =>
            File.ReadAllText(Path.Combine(set.Location, f.PhysicalPath ?? f.Path))).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(@"one\two")]
    [InlineData("one:two")]
    public void A_zip_refuses_unrepresentable_members_before_publishing_an_archive(string member)
    {
        var task = NewTask();
        task.Archive.Format = ArchiveFormats.Zip;
        File.WriteAllText(Path.Combine(task.Sources[0].Path, member), "do not lose this name");
        var result = Run(task, 0);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Contains(member, result.ErrorMessage);
        Assert.Empty(SetCatalog.Scan(task.Destinations[0].Path, task.Id));
    }

    [Fact]
    public void A_strict_backup_resolves_unknown_case_behavior_before_rejecting_distinct_source_names()
    {
        var task = NewTask();
        string source = task.Sources[0].Path, dest = task.Destinations[0].Path;
        File.WriteAllText(Path.Combine(source, "Report"), "capital");
        Assert.SkipWhen(File.Exists(Path.Combine(source, "report")), "Requires a case-sensitive test volume.");
        File.WriteAllText(Path.Combine(source, "report"), "lower");
        _platform.PassiveRules = new FilePathLimits();
        var run = Run(task, 0);
        Check(run);
        Assert.True(_platform.ProbeCalls > 0);
        string set = Assert.Single(SetCatalog.Scan(dest, task.Id)).Location;
        Assert.Equal("capital", File.ReadAllText(Path.Combine(set, "Report")));
        Assert.Equal("lower", File.ReadAllText(Path.Combine(set, "report")));
    }

    [Fact]
    public void A_case_only_rename_on_an_insensitive_mirror_never_deletes_the_previous_file()
    {
        var task = NewTask();
        task.BackupType = BackupTypes.Mirror;
        string source = task.Sources[0].Path, nas = task.Destinations[0].Path;
        _platform.Rules = new FilePathLimits { CaseSensitive = false, NormalizationSensitive = false };
        File.WriteAllText(Path.Combine(source, "Before"), "keep");
        Check(Run(task, 0));
        File.Move(Path.Combine(source, "Before"), Path.Combine(source, "rename"));
        File.Move(Path.Combine(source, "rename"), Path.Combine(source, "before"));
        var result = Run(task, 1);
        Assert.Equal(RunStatuses.Error, result.Status);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(nas, "Before")));
        Assert.Equal("run-0", SetCatalog.TryReadHeader(Path.Combine(nas, SetManifest.FileName))!.RunId);
    }

    [Fact]
    public void Mac_v7_case_insensitive_state_is_upgraded_preserving_prior_rows_and_distinct_new_names()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Only macOS databases used NOCASE and need migration.");
        string db = Path.Combine(_root, "agent.db");
        using (var connection = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE file_state(task_id TEXT, base INTEGER, path TEXT COLLATE NOCASE, size INTEGER, mtime INTEGER,
                    PRIMARY KEY(task_id,base,path)) WITHOUT ROWID;
                INSERT INTO file_state VALUES ('job',0,'/Doc',1,5);
                PRAGMA user_version=7;
                """;
            command.ExecuteNonQuery();
        }
        var state = new AgentDatabase(db);
        var files = state.LoadFileState("job", false);
        Assert.Equal(new FileStamp(1, 5), files["/Doc"]);
        files.Add("/doc", new FileStamp(2, 6));
        state.CommitRun("job", new CommittedRun("r", BackupTypes.Full, "set", Start), files);
        var reopened = new AgentDatabase(db).LoadFileState("job", true);
        Assert.Equal(2, reopened.Count);
        Assert.Equal(2, reopened["/doc"].Size);
        Assert.Equal(1, reopened["/Doc"].Size);
    }

    private TaskDefinition NewTask()
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        return new TaskDefinition
        {
            Name = "unix", BackupType = BackupTypes.Incremental,
            Sources = [new TaskSource { Path = source }],
            Destinations = [new TaskDestination { Path = Path.Combine(_root, "nas") }],
            Layout = new LayoutOptions { NameTemplate = "set", KeepTopDir = false },
            Vss = new VssOptions { Enabled = false }, Verify = new VerifyOptions { EveryRuns = 1 },
        };
    }

    private BackupResult Run(TaskDefinition task, int day)
    {
        using var gate = new PauseGate();
        return new BackupEngine(_platform, _state, _log).Run(new BackupRequest
        {
            Task = task, RunId = $"run-{day}", Trigger = RunTriggers.Manual,
            StartedAt = Start.AddDays(day), TimeZone = TimeZoneInfo.Utc,
        }, gate, TestContext.Current.CancellationToken);
    }

    private static void Check(BackupResult result) => Assert.True(result.Status == RunStatuses.Success, result.ErrorMessage);

    private sealed class Platform : LocalBackupPlatform
    {
        public FilePathLimits Rules { get; set; } = new(MaxComponentUtf8: 255) { CaseSensitive = true, NormalizationSensitive = true };
        public FilePathLimits? PassiveRules { get; set; }
        public int ProbeCalls { get; private set; }
        public override FilePathLimits GetFilePathLimits(LocalStore store, CancellationToken cancellationToken) => PassiveRules ?? Rules;
        public override FilePathLimits ProbeFilePathLimits(LocalStore store, Action<string> warn, CancellationToken cancellationToken)
        {
            ProbeCalls++;
            return Rules;
        }
    }

    private sealed class Log : IRunLog
    {
        public void Write(RunLogLevel level, string message) { }
    }
}
