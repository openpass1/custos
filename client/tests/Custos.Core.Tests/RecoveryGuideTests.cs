using System.Globalization;
using System.Text;
using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Tests;

[Collection(nameof(MessagesCultureTests))]
public sealed class RecoveryGuideTests : IDisposable
{
    private readonly CultureInfo? _previous = Messages.Culture;

    public void Dispose() => Messages.Culture = _previous;

    [Theory]
    [InlineData("en-US", "CUSTOS recovery plan", "The manifests in the chain match the receipt.", "Check free space")]
    [InlineData("ru-RU", "План восстановления CUSTOS", "Манифесты цепочки совпадают с квитанцией.", "Проверьте свободное место")]
    public void A_receipt_confirms_the_chain_but_the_guide_is_still_only_a_preview(
        string culture, string title, string verified, string nextStep)
    {
        Messages.Culture = CultureInfo.GetCultureInfo(culture);
        string text = RecoveryGuide.Build(Plan());

        Assert.StartsWith(title, text, StringComparison.Ordinal);
        Assert.Contains(verified, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuidePreview, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuideUnchecked, text, StringComparison.Ordinal);
        Assert.Contains("Reports", text, StringComparison.Ordinal);
        Assert.Contains("2026-12-29 12:30:00 +03:00", text, StringComparison.Ordinal);
        int first = text.IndexOf("1. \"base\"", StringComparison.Ordinal);
        Assert.True(first >= 0 && text.IndexOf("2. \"update\"", StringComparison.Ordinal) > first);
        Assert.Contains("ZIP", text, StringComparison.Ordinal);
        Assert.Contains(@"C:\Invoices", text, StringComparison.Ordinal);
        Assert.Contains("invoices/invoice.txt", text, StringComparison.Ordinal);
        Assert.Contains("/trial/files/invoices/invoice.txt", text, StringComparison.Ordinal);
        Assert.Contains("db/orders.sqlite", text, StringComparison.Ordinal);
        Assert.Contains("/trial/files/db/orders.sqlite", text, StringComparison.Ordinal);
        Assert.Contains(Messages.ReadmeSqlite, text, StringComparison.Ordinal);
        Assert.Contains(nextStep, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryTarget, text, StringComparison.Ordinal);
        Assert.Contains(Messages.MixedCaptureResult, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideValidate, text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_mixed_capture_note_requires_both_file_sources_and_a_database_export()
    {
        var plan = Plan();
        Assert.DoesNotContain(Messages.MixedCaptureResult, RecoveryGuide.Build(plan with { Dumps = [] }), StringComparison.Ordinal);
        plan.Header.Sources.Clear();
        Assert.DoesNotContain(Messages.MixedCaptureResult, RecoveryGuide.Build(plan), StringComparison.Ordinal);
    }

    [Fact]
    public void Restoring_only_roles_does_not_suggest_creating_or_checking_a_database()
    {
        string text = RecoveryGuide.Build(Plan() with
        {
            Dumps = [new RecoveryDump(DbEngines.PostgreSql, null, "db/roles.sql", "/trial/db/roles.sql", false)],
        });
        Assert.Contains(Messages.RecoveryGuideIsolation, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideRoleWarning, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.MixedCaptureResult, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuidePostgres, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuideValidate, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Role_exports_do_not_add_database_import_instructions_for_a_different_engine()
    {
        var plan = Plan();
        string text = RecoveryGuide.Build(plan with
        {
            Dumps = [.. plan.Dumps, new RecoveryDump(DbEngines.PostgreSql, null, "db/roles.sql", "/trial/db/roles.sql", false)],
        });
        Assert.Contains(Messages.RecoveryGuideRoleWarning, text, StringComparison.Ordinal);
        Assert.Contains(Messages.ReadmeSqlite, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuidePostgres, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Unchecked_incomplete_and_skipped_items_are_explicit_and_never_treated_as_usable_dumps()
    {
        var plan = Plan() with
        {
            ManifestVerified = false, SourceIncomplete = true, Existing = RestoreExisting.OverwriteOlder,
            FilesSelected = 43, FilesSkipped = 3, Conflicts = 1, Problems = ["Destination blocked"],
            Examples = [new RecoveryExample("base", "a.txt", "/trial/a.txt", true)],
            Dumps =
            [
                new RecoveryDump(DbEngines.Sqlite, "missing", null, null, false),
                new RecoveryDump(DbEngines.PostgreSql, "old", "db/old.sql", "/trial/db/old.sql", true),
            ],
        };
        string text = RecoveryGuide.Build(plan);
        Assert.Contains(Messages.RecoveryGuideUnchecked, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuideVerified, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RestoreSetIncomplete, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideOlder, text, StringComparison.Ordinal);
        Assert.Contains(Messages.Format(Messages.RecoveryGuideCounts, 43, 3, 1), text, StringComparison.Ordinal);
        Assert.Contains(Messages.Format(Messages.RecoveryGuideOmitted, 42), text, StringComparison.Ordinal);
        Assert.Contains(Messages.Format(Messages.RecoveryGuideDumps, 2, 1, 1), text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideConflict, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideSkipWarning, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.MixedCaptureResult, text, StringComparison.Ordinal);
        Assert.Contains("Destination blocked", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuideImport, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.ReadmeSqlite, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Incomplete_and_early_sql_exports_never_generate_loading_instructions()
    {
        var plan = Plan() with
        {
            ManifestVerified = false, SourceIncomplete = true,
            Dumps =
            [
                new RecoveryDump(DbEngines.MySql, "broken", "db/a.sql", "/trial/db/a.incomplete.sql", false, false),
                new RecoveryDump(DbEngines.PostgreSql, "unknown", "db/b.sql", "/trial/db/b.sql", false, null),
            ],
        };
        string text = RecoveryGuide.Build(plan);
        Assert.Contains(Messages.Format(Messages.RecoveryGuideIncompleteDumps, 1), text, StringComparison.Ordinal);
        Assert.Contains(Messages.Format(Messages.RecoveryGuidePendingDumps, 1), text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideIncompleteDump, text, StringComparison.Ordinal);
        Assert.Contains("/trial/db/a.incomplete.sql", text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuidePendingDump, text, StringComparison.Ordinal);
        Assert.Contains("/trial/db/b.sql", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuideImport, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuideMysql, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuidePostgres, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Original_files_and_an_independent_dump_location_have_distinct_instructions()
    {
        var plan = Plan() with
        {
            ManifestVerified = false, TargetFolder = null, Existing = RestoreExisting.Overwrite, DumpsFolder = "/sql-trial",
            Examples = [new RecoveryExample("base", "invoices/invoice.txt", @"C:\Invoices\invoice.txt", false)],
            Dumps =
            [
                new RecoveryDump(DbEngines.PostgreSql, null, "db/roles.sql", "/sql-trial/db/roles.sql", false),
                new RecoveryDump(DbEngines.PostgreSql, "reports", "db/reports.sql", "/sql-trial/db/reports.sql", false),
            ],
        };
        string text = RecoveryGuide.Build(plan);
        Assert.Contains(Messages.RestoreToOriginal, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideReplace, text, StringComparison.Ordinal);
        Assert.Contains("/sql-trial/db/roles.sql", text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideRoleWarning, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuidePostgres, text, StringComparison.Ordinal);
        Assert.Contains(Messages.MixedCaptureResult, text, StringComparison.Ordinal);
        Assert.Contains(Messages.ReadmePostgresNote, text, StringComparison.Ordinal);

        string omitted = RecoveryGuide.Build(plan with { DumpsFolder = null, Dumps = [new RecoveryDump(DbEngines.PostgreSql, null, "db/roles.sql", null, true)] });
        Assert.Contains(Messages.RecoveryGuideNoDumpFolder, omitted, StringComparison.Ordinal);
        Assert.DoesNotContain(Messages.RecoveryGuideImport, omitted, StringComparison.Ordinal);
    }

    [Fact]
    public void External_values_cannot_add_lines_change_direction_or_expose_connection_details()
    {
        var plan = Plan();
        plan.Header.TaskName = "text\"\r\nFORGED\u202E\u2029\u001B";
        plan.Header.Computer = "PRIVATE-COMPUTER";
        plan.Header.Sources.Add(new ManifestSource { Path = "sftp://alice:PRIVATE-PASSWORD@server/files" });
        plan.Header.Sources.Add(new ManifestSource { Path = @"C:\Users\alice@example.com\Documents" });
        plan.Header.Databases.Add(new ManifestDatabase { Server = "PRIVATE-SERVER", Error = "PRIVATE-DRIVER" });
        string text = RecoveryGuide.Build(plan with
        {
            Problems = ["PWD=PRIVATE-DSN"],
            Dumps = [new RecoveryDump(DbEngines.MySql, "orders\t\nFORGED", "db/a.sql", "/trial/db/a.sql", false)],
        });

        Assert.DoesNotContain("PRIVATE-", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\nFORGED", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", text, StringComparison.Ordinal);
        Assert.Contains(@"text\u0022\u000D\u000AFORGED\u202E\u2029\u001B", text, StringComparison.Ordinal);
        Assert.Contains(@"orders\u0009\u000AFORGED", text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuidePrivate, text, StringComparison.Ordinal);
        Assert.Contains(@"C:\Users\alice@example.com\Documents", text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideMysql, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_chains_and_names_leave_space_for_late_database_types_and_final_checks()
    {
        Messages.Culture = CultureInfo.GetCultureInfo("ru-RU");
        string huge = new('界', 4096);
        var plan = Plan();
        var set = new StoredSet("private", new SetManifestHeader { SetName = huge });
        plan.Header.Sources = [.. Enumerable.Repeat(new ManifestSource { Path = huge, Target = huge }, 200)];
        var dump = new RecoveryDump(DbEngines.SqlServer, huge, huge, huge, false);
        string text = RecoveryGuide.Build(plan with
        {
            Chain = [.. Enumerable.Repeat(set, 512)], TargetFolder = huge, Problems = [.. Enumerable.Repeat(huge, 10)],
            FilesSelected = 200, Examples = [.. Enumerable.Repeat(new RecoveryExample(huge, huge, huge, false), 10)],
            Dumps =
            [
                .. Enumerable.Repeat(dump, 100), dump with { Engine = DbEngines.Firebird },
                dump with { Engine = DbEngines.Oracle }, dump with { Engine = DbEngines.MongoDb },
            ],
        });
        Assert.True(new UTF8Encoding(false, true).GetByteCount(text) <= 64 * 1024);
        Assert.Contains(Messages.RecoveryGuideShortened, text, StringComparison.Ordinal);
        Assert.DoesNotContain(huge, text, StringComparison.Ordinal);
        Assert.Contains(Messages.ReadmeSqlServer, text, StringComparison.Ordinal);
        Assert.Contains(Messages.ReadmeFirebird, text, StringComparison.Ordinal);
        Assert.Contains(Messages.ReadmeOracle, text, StringComparison.Ordinal);
        Assert.Contains(Messages.ReadmeMongo, text, StringComparison.Ordinal);
        Assert.Contains(Messages.RecoveryGuideValidate, text, StringComparison.Ordinal);
    }

    private static RecoveryPlan Plan()
    {
        var full = new SetManifestHeader { SetName = "base", BackupType = BackupTypes.Full };
        var chosen = new SetManifestHeader
        {
            TaskName = "Reports", SetName = "update", BackupType = BackupTypes.Incremental,
            StartedAt = new DateTimeOffset(2026, 12, 29, 12, 30, 0, TimeSpan.FromHours(3)),
            Sources = [new ManifestSource { Path = @"C:\Invoices", Target = "invoices" }],
        };
        var first = new StoredSet("PRIVATE-LOCATION", full);
        var last = new StoredSet("update.zip", chosen) { Storage = SetStorage.Archive, Format = ArchiveFormats.Zip };
        return new RecoveryPlan(chosen, [first, last], "/trial/files", null, RestoreExisting.Skip, true, 1, 0, 0, false,
            [new RecoveryExample("base", "invoices/invoice.txt", "/trial/files/invoices/invoice.txt", false)],
            [new RecoveryDump(DbEngines.Sqlite, "orders", "db/orders.sqlite", "/trial/files/db/orders.sqlite", false)], []);
    }
}
