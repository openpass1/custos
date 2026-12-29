using System.Security.Cryptography;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplateRecipientTests
{
    // Nothing needs to exist at these paths. Binding precedes the service's filesystem checks.
    private static string Local(string leaf) =>
        Path.Combine(OperatingSystem.IsWindows() ? @"C:\custos-recipient" : "/srv/custos-recipient", leaf);

    private static TrustedTemplate Trust(TemplateSource[] sources, TemplateDatabase[] databases, TemplateFilters? filters = null)
    {
        var rules = TemplateAuthor.Create("Public rules", sources, databases, filters ?? new TemplateFilters([], [], []));
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] package = TemplatePackage.Sign(TemplateDocument.WriteForReview(rules), signer);
        return TemplatePackage.Inspect(package, new Version(2, 0, 0)).Trust(TemplatePackage.Publisher(signer));
    }

    private static TrustedTemplate Files() => Trust([new("docs", "folder", true)], []);

    private static TemplateBindings Choices() => new()
    {
        Name = "My local task",
        Sources = [new("docs", Local("documents"))],
        Destinations = [new() { Path = Local("backups") }],
    };

    private static void Reject(string code, TrustedTemplate template, TemplateBindings bindings)
    {
        var error = Assert.Throws<TemplateException>(() => TemplateRecipient.Bind(template, bindings));
        Assert.Equal(code, error.Code);
        Assert.Equal(code, error.Message);
    }

    [Fact]
    public void Files_keep_signed_order_and_masks_but_use_new_local_identifiers()
    {
        var trusted = Trust([new("docs", "folder", true), new("notes", "file", false)], [],
            new TemplateFilters(["reports/*"], [], ["reports/cache"], SkipHidden: true, SkipSystem: false, SkipTemp: false));
        var choices = Choices();
        choices.Sources.Insert(0, new("notes", Local("notes.txt")));
        choices.Schedule = new() { Type = ScheduleTypes.Weekly, Times = ["08:15"], DaysOfWeek = [2, 4], CatchUp = false };
        var task = TemplateRecipient.Bind(trusted, choices);
        var second = TemplateRecipient.Bind(trusted, choices);

        Assert.NotEqual(trusted.Definition.Id, Guid.Parse(task.Id));
        Assert.NotEqual(second.Id, task.Id);
        Assert.Equal("My local task", task.Name);
        Assert.False(task.Enabled);
        Assert.Equal(BackupTypes.Full, task.BackupType);
        Assert.Equal(RetentionModes.None, task.Retention.Mode);
        Assert.False(task.Vss.Enabled);
        Assert.False(task.Copy.PreserveAcl);
        Assert.Equal(1, task.Verify.EveryRuns);
        Assert.Null(task.Application);
        Assert.Null(task.ProfileSid);
        Assert.Null(task.WorkspaceDatabaseId);
        Assert.Null(task.ExtensionData);
        Assert.Empty(task.Events.Pre);
        Assert.Empty(task.Events.Post);
        Assert.Equal(AfterActions.None, task.Events.After);
        Assert.Equal([Local("documents"), Local("notes.txt")], task.Sources.Select(s => s.Path));
        Assert.Equal([SourceKinds.Folder, SourceKinds.File], task.Sources.Select(s => s.Kind));
        Assert.True(task.Sources[0].Recursive);
        Assert.False(task.Sources[1].Recursive);
        Assert.NotEqual(task.Sources[0].Id, second.Sources[0].Id);
        Assert.NotEqual(choices.Destinations[0].Id, Assert.Single(task.Destinations).Id);
        Assert.NotEqual(task.Destinations[0].Id, second.Destinations[0].Id);

        Assert.Empty(task.Filters.Exclude);
        var filter = new FileFilter(task.Filters);
        Assert.True(filter.IncludesFile("a.tmp", @"reports\a.tmp", "unused", FileAttributes.Temporary));
        Assert.False(filter.IncludesFile("a.tmp", "reports/a.tmp", "unused", FileAttributes.Hidden));
        Assert.False(filter.IncludesFile("a.tmp", @"other\a.tmp", "unused", FileAttributes.Normal));
        Assert.False(filter.IncludesFolder("cache", @"reports\cache", "unused", FileAttributes.Normal));

        task.Filters.Include.Clear();
        Assert.Equal("reports/*", Assert.Single(trusted.Definition.Filters.Include));
        choices.Schedule.Times.Clear();
        choices.Schedule.DaysOfWeek.Clear();
        choices.Destinations[0].Path = "changed";
        Assert.Equal("08:15", Assert.Single(task.Schedule.Times));
        Assert.Equal([2, 4], task.Schedule.DaysOfWeek);
        Assert.Equal(Local("backups"), task.Destinations[0].Path);
    }

    [Fact]
    public void Mixed_plan_requires_manual_quiescence_and_a_single_local_sqlite_file()
    {
        var template = Trust([new("docs", "folder", false)], [new("store", DbEngines.Sqlite)]);
        var choices = Choices();
        var db = new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = Local("shop.sqlite") };
        choices.Databases = [new("store", db)];
        Reject("quiesce_required", template, choices);
        choices.QuiesceConfirmed = true;
        choices.Schedule.Type = ScheduleTypes.Daily;
        Reject("invalid_schedule", template, choices);
        choices.Schedule.Type = ScheduleTypes.Manual;
        choices.Schedule.CatchUp = true;
        Reject("invalid_schedule", template, choices);
        choices.Schedule.CatchUp = false;
        var task = TemplateRecipient.Bind(template, choices);
        Assert.False(Assert.Single(task.Sources).Recursive);
        var bound = Assert.Single(task.DbServers);
        Assert.True(bound.AllDatabases);
        Assert.NotEqual(db.Id, bound.Id);
        Assert.Equal(Local("shop.sqlite"), bound.DatabasePath);
        Assert.False(task.Schedule.CatchUp);
        Assert.Equal(ScheduleTypes.Manual, task.Schedule.Type);
        db.AllDatabases = false;
        Reject("invalid_database", template, choices);
        db.AllDatabases = true;
        db.DatabasePath = "//server/share/shop.sqlite";
        Reject("invalid_database", template, choices);
        db.DatabasePath = Local("shop.sqlite");
        db.CredentialId = "unexpected";
        Reject("invalid_database", template, choices);
    }

    [Fact]
    public void Servers_must_match_their_slots_and_retain_only_explicit_local_selections()
    {
        var template = Trust([], [new("shop", DbEngines.MySql), new("logs", DbEngines.Firebird)]);
        var choices = Choices();
        choices.Sources.Clear();
        var mysql = new TaskDatabaseServer { Engine = DbEngines.MySql, Host = "db.example", CredentialId = "local-db",
            BinDir = Local("bin"), AllDatabases = false, Include = ["products", "orders"] };
        var firebird = new TaskDatabaseServer { Engine = DbEngines.Firebird, Host = "logs.example", CredentialId = "local-firebird",
            BinDir = Local("bin"), DatabasePath = "log_alias" };
        choices.Databases = [new("logs", firebird), new("shop", mysql)];
        Reject("global_roles_required", template, choices);
        choices.GlobalRolesConfirmed = true;
        var task = TemplateRecipient.Bind(template, choices);
        Assert.Empty(task.Sources);
        Assert.Equal([DbEngines.MySql, DbEngines.Firebird], task.DbServers.Select(db => db.Engine));
        Assert.Equal("log_alias", task.DbServers[1].DatabasePath);
        Assert.True(task.DbServers[1].AllDatabases);
        Assert.False(task.DbServers[0].AllDatabases);
        Assert.Equal("local-db", task.DbServers[0].CredentialId);
        Assert.NotEqual(mysql.Id, task.DbServers[0].Id);
        mysql.Include.Clear();
        Assert.Equal(["products", "orders"], task.DbServers[0].Include);
        Reject("invalid_database", template, choices);
        mysql.AllDatabases = true;
        Reject("invalid_database", template, choices);
        mysql.AllDatabases = false;
        mysql.Include = ["*"];
        Reject("invalid_database", template, choices);
        mysql.Include = ["-reports"];
        Reject("invalid_database", template, choices);
        mysql.Include = ["products", "products"];
        Reject("invalid_database", template, choices);
        mysql.Include = ["products"];
        mysql.Engine = DbEngines.MariaDb;
        Reject("invalid_database", template, choices);
        mysql.Engine = DbEngines.MySql;
        mysql.WorkspaceInstanceId = "private";
        Reject("invalid_database", template, choices);
        mysql.WorkspaceInstanceId = null;
        mysql.DataDir = Local("private");
        Reject("invalid_database", template, choices);
        mysql.DataDir = null;
        mysql.ExtensionData = new() { ["workspace_instance_id"] = default };
        Reject("invalid_database", template, choices);
    }

    [Fact]
    public void Both_slot_lists_are_exact_and_case_sensitive()
    {
        var template = Trust([new("docs", "folder", true), new("other", "folder", true)], [new("db", DbEngines.Sqlite)]);
        var choices = Choices();
        choices.QuiesceConfirmed = true;
        choices.Databases = [new("db", new() { Engine = DbEngines.Sqlite, DatabasePath = Local("data.db") })];
        Reject("invalid_slot", template, choices);
        choices.Sources.Add(new("docs", Local("other")));
        Reject("invalid_slot", template, choices);
        choices.Sources[1] = new("OTHER", Local("other"));
        Reject("invalid_slot", template, choices);
        choices.Sources[1] = new("other", Local("other"));
        choices.Databases.Add(choices.Databases[0]);
        Reject("invalid_slot", template, choices);
        choices.Databases = [new("unknown", choices.Databases[0].Server)];
        Reject("invalid_slot", template, choices);
        choices.Databases.Clear();
        Reject("invalid_slot", template, choices);
    }

    [Fact]
    public void Only_an_explicit_share_folder_can_take_a_source_account()
    {
        var template = Files();
        var choices = Choices();
        choices.Sources = [new("docs", Local("data"), "account")];
        Reject("invalid_source", template, choices);
        choices.Sources = [new("docs", @"\\nas\documents\inbox", "account")];
        var source = Assert.Single(TemplateRecipient.Bind(template, choices).Sources);
        Assert.Equal(SourceKinds.Unc, source.Kind);
        Assert.Equal("account", source.CredentialId);
        choices.Sources = [new("docs", "//nas/documents")];
        Assert.Null(Assert.Single(TemplateRecipient.Bind(template, choices).Sources).CredentialId);
        Reject("invalid_source", Trust([new("docs", "file", false)], []), choices);
    }

    [Fact]
    public void Paths_cannot_expand_or_traverse_when_the_service_runs()
    {
        var template = Files();
        var choices = Choices();
        string[] paths = ["", "relative", "../folder", @"\\nas", @"\\.\share", @"\\?\C:\data", "//nas/share/../other",
            Local("../other"), Local("sub/./file"), Local("%USERPROFILE%"), Local("$HOME"), Local("{task}"), Local("*.txt"), Local("a?")];
        foreach (string path in paths)
        {
            choices.Sources = [new("docs", path)];
            Reject("invalid_source", template, choices);
        }
    }

    [Fact]
    public void Targets_require_real_choices_and_cannot_supply_extensions()
    {
        var template = Files();
        var choices = Choices();
        choices.Destinations.Clear();
        Reject("invalid_destination", template, choices);
        TaskDestination[] invalid =
        [
            new(), new() { Path = Local("out"), CredentialId = "unexpected" },
            new() { Path = Local("out"), ExtensionData = new() { ["hidden"] = default } },
            new() { Kind = DestinationKinds.Unc, Path = Local("out") },
            new() { Kind = DestinationKinds.Usb, Path = "../escape", UsbLabel = "BACKUPS" },
            new() { Kind = DestinationKinds.S3, Bucket = "bucket" },
            new() { Kind = DestinationKinds.Sftp, Host = "nas", CredentialId = "account" },
            new() { Kind = DestinationKinds.WebDav, Host = "https://user:password@nas" },
            new() { Kind = DestinationKinds.WebDav, Host = "http://nas", CredentialId = "account", ServerFingerprint = "pin" },
            new() { Kind = DestinationKinds.WebDav, Host = "nas", Port = 80, CredentialId = "account", ServerFingerprint = "pin" },
            new() { Kind = DestinationKinds.S3, Endpoint = "http://nas", Bucket = "reports", CredentialId = "account", ServerFingerprint = "pin" },
            new() { Kind = DestinationKinds.GDrive },
            new() { Kind = "unknown", Path = Local("out") },
        ];
        foreach (var target in invalid)
        {
            choices.Destinations = [target];
            Reject("invalid_destination", template, choices);
        }
        choices.Destinations = [new() { Path = Local("out") },
            new() { Kind = DestinationKinds.GDrive, CredentialId = "storage", PartMb = 128 }];
        var task = TemplateRecipient.Bind(template, choices);
        Assert.Equal([DestinationKinds.Local, DestinationKinds.GDrive], task.Destinations.Select(d => d.Kind));
        Assert.Equal(ArchiveFormats.Zip, task.Archive.Format);
        Assert.Equal("storage", task.Destinations[1].CredentialId);
        Assert.Equal(128, task.Destinations[1].PartMb);
    }

    [Fact]
    public void Remote_aliases_do_not_make_independent_copies()
    {
        var template = Files();
        var choices = Choices();
        choices.Destinations =
        [
            new() { Kind = DestinationKinds.Ftp, Host = "NAS", Path = "/copies", CredentialId = "local" },
            new() { Kind = DestinationKinds.Ftp, Host = "nas", Port = 21, Path = "/copies/", CredentialId = "local" },
        ];
        Reject("invalid_destination", template, choices);
        choices.Destinations[1].Path = "/different";
        Assert.Equal(2, TemplateRecipient.Bind(template, choices).Destinations.Count);
        choices.Destinations =
        [
            new() { Kind = DestinationKinds.GDrive, CredentialId = "storage", Path = "copies" },
            new() { Kind = DestinationKinds.GDrive, CredentialId = "storage", Path = "copies" },
        ];
        Reject("invalid_destination", template, choices);
        choices.Destinations[1].CredentialId = "different";
        Assert.Equal(2, TemplateRecipient.Bind(template, choices).Destinations.Count);
        choices.Destinations =
        [
            new() { Kind = DestinationKinds.S3, Bucket = "reports", CredentialId = "first", Path = "current" },
            new() { Kind = DestinationKinds.S3, Bucket = "reports", CredentialId = "second", Path = "current/" },
        ];
        Reject("invalid_destination", template, choices);
        choices.Destinations[0].Endpoint = "storage.local";
        choices.Destinations[1].Endpoint = "https://storage.local/";
        Reject("invalid_destination", template, choices);
    }

    [Fact]
    public void Invalid_local_names_and_schedules_never_create_a_draft()
    {
        var template = Files();
        var choices = Choices();
        choices.Name = " ";
        Reject("invalid_bindings", template, choices);
        choices.Name = "Local";
        choices.Schedule = new() { Type = ScheduleTypes.Weekly, DaysOfWeek = [] };
        Reject("invalid_schedule", template, choices);
        choices.Schedule = new() { Type = ScheduleTypes.Daily, DaysOfWeek = [8] };
        Reject("invalid_schedule", template, choices);
        choices.Schedule = new() { Times = ["24:00"] };
        Reject("invalid_schedule", template, choices);
        choices.Schedule = new() { ExtensionData = new() { ["future"] = default } };
        Reject("invalid_schedule", template, choices);
    }
}
