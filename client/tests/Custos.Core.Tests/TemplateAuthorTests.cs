using System.Text;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplateAuthorTests
{
    [Fact]
    public void Mixed_template_publishes_only_selected_slots_and_an_independent_title()
    {
        var task = new TaskDefinition
        {
            Id = "PRIVATE-task", Name = "PRIVATE-name", Comment = "PRIVATE-comment", Revision = 42,
            ProfileSid = "PRIVATE-sid", UpdatedBy = "PRIVATE-user",
            Sources =
            [
                new() { Kind = SourceKinds.File, Path = @"C:\PRIVATE-file" },
                new() { Path = @"C:\PRIVATE-unselected" },
                new() { Kind = SourceKinds.Unc, Path = @"\\PRIVATE-host\share", Id = "PRIVATE-id",
                    CredentialId = "PRIVATE-account", Recursive = false },
            ],
            DbServers =
            [
                new() { Engine = DbEngines.MySql },
                new() { Engine = DbEngines.PostgreSql, Id = "PRIVATE-server", Host = "PRIVATE-host",
                    CredentialId = "PRIVATE-login", BinDir = "PRIVATE-bin", Include = ["PRIVATE-database"] },
            ],
            Filters = new() { Include = [@"C:\PRIVATE\*"], SkipHidden = true, SkipSystem = false, SkipTemp = false },
            Destinations = [new() { Path = "PRIVATE-destination", CredentialId = "PRIVATE-storage" }],
            Events = new() { Pre = [new() { Command = "PRIVATE-command" }] },
            Archive = new() { PasswordCredentialId = "PRIVATE-password" },
            // An undefined JSON element would fail an attempt to serialize or clone the full task.
            ExtensionData = new() { ["PRIVATE-extension"] = default },
        };

        var definition = TemplateAuthor.FromTask(task, "Public plan", [2, 0], [1], includeFilters: false);
        byte[] bytes = TemplateDocument.Write(definition);
        Assert.DoesNotContain("PRIVATE", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        var decoded = TemplateDocument.Read(bytes);
        Assert.Equal("Public plan", decoded.Title);
        Assert.NotEqual(Guid.Empty, decoded.Id);
        Assert.NotEqual(decoded.Id, TemplateAuthor.FromTask(task, "Public plan", [2, 0], [1], false).Id);
        Assert.Equal(1, decoded.Revision);
        Assert.Equal("2.0.0", decoded.MinimumClient);
        Assert.Equal([new TemplateSource("files-1", "folder", false), new TemplateSource("files-2", "file", false)], decoded.Sources);
        Assert.Equal(new TemplateDatabase("database-1", "postgresql"), Assert.Single(decoded.Databases));
        Assert.Equal("quiesce", decoded.Consistency);
        Assert.Equal(["files", "database", "verify"], decoded.RestoreSteps);
        Assert.Empty(decoded.Filters.Include);
        Assert.Empty(decoded.Filters.Exclude);
        Assert.Empty(decoded.Filters.ExcludeDirs);
        Assert.False(decoded.Filters.SkipHidden);
        Assert.True(decoded.Filters.SkipSystem);
        Assert.True(decoded.Filters.SkipTemp);
        Assert.Equal("PRIVATE-name", task.Name);
        Assert.Equal(42, task.Revision);
        Assert.True(task.Sources[0].Recursive);
        Assert.Equal(SourceKinds.Unc, task.Sources[2].Kind);
        Assert.Equal("PRIVATE-account", task.Sources[2].CredentialId);
        Assert.Equal("PRIVATE-database", Assert.Single(task.DbServers[1].Include));
    }

    [Fact]
    public void Files_can_include_portable_filters_without_changing_the_task()
    {
        var task = new TaskDefinition
        {
            Sources = [new() { Path = @"C:\PRIVATE" }],
            Filters = new() { Include = [@"Отчёты\*.pdf"], ExcludeDirs = [@"docs\cache?"],
                SkipHidden = true, SkipSystem = false, SkipTemp = false },
        };
        var definition = TemplateAuthor.FromTask(task, "Документы", [0], [], includeFilters: true);
        Assert.Equal(new TemplateSource("files-1", "folder", true), Assert.Single(definition.Sources));
        Assert.Empty(definition.Databases);
        Assert.Equal("files", definition.Consistency);
        Assert.Equal(["files", "verify"], definition.RestoreSteps);
        Assert.Equal("Отчёты/*.pdf", Assert.Single(definition.Filters.Include));
        Assert.Equal(["~$*", "*.tmp", "*.log"], definition.Filters.Exclude);
        Assert.Equal("docs/cache?", Assert.Single(definition.Filters.ExcludeDirs));
        Assert.True(definition.Filters.SkipHidden);
        Assert.False(definition.Filters.SkipSystem);
        Assert.False(definition.Filters.SkipTemp);
        Assert.Equal(@"Отчёты\*.pdf", Assert.Single(task.Filters.Include));
        Assert.Equal(@"docs\cache?", Assert.Single(task.Filters.ExcludeDirs));
        task.Filters.Exclude.Clear();
        Assert.Equal(["~$*", "*.tmp", "*.log"], definition.Filters.Exclude);
    }

    [Fact]
    public void Database_templates_need_no_file_slots_and_publish_only_engine_names()
    {
        string[] engines = ["sqlite", "mysql", "mariadb", "postgresql", "mssql", "firebird", "oracle", "mongodb"];
        var task = new TaskDefinition
        {
            DbServers = [.. engines.Select(e => new TaskDatabaseServer { Engine = e, DatabasePath = @"C:\PRIVATE.db",
                BackupDirectory = "PRIVATE-backup", ServiceName = "PRIVATE-service", Exclude = ["PRIVATE-table"] })],
        };
        int[] selected = [.. Enumerable.Range(0, engines.Length)];
        var definition = TemplateAuthor.FromTask(task, "Databases", [], selected, includeFilters: false);
        Assert.Empty(definition.Sources);
        Assert.Equal(engines, definition.Databases.Select(db => db.Engine));
        Assert.Equal("database-8", definition.Databases[^1].Slot);
        Assert.Equal("database", definition.Consistency);
        Assert.Equal(["database", "verify"], definition.RestoreSteps);
        Assert.DoesNotContain("PRIVATE", Encoding.UTF8.GetString(TemplateDocument.Write(definition)), StringComparison.Ordinal);
        Assert.Throws<TemplateException>(() => TemplateAuthor.FromTask(task, "Databases", [], selected, includeFilters: true));
    }

    [Theory]
    [InlineData(@"C:\PRIVATE\*")]
    [InlineData(@"\\PRIVATE\share\*")]
    [InlineData("/home/PRIVATE/*")]
    [InlineData(@"%USERPROFILE%\PRIVATE")]
    [InlineData("$HOME/PRIVATE")]
    [InlineData("~/PRIVATE")]
    [InlineData("data/../PRIVATE")]
    [InlineData("data/.ssh/PRIVATE")]
    [InlineData("S-1-12-1-100-200-300-400/*")]
    [InlineData("db-192.0.2.1-*.log")]
    [InlineData("936b86c8-0946-42ff-9812-b13af4a27b15/*")]
    [InlineData("password=PRIVATE")]
    public void Unsafe_masks_are_rejected_without_echoing_author_data(string mask)
    {
        var task = new TaskDefinition { Sources = [new()], Filters = new() { Exclude = [mask] } };
        var error = Assert.Throws<TemplateException>(() => TemplateAuthor.FromTask(task, "Files", [0], [], true));
        Assert.Equal("invalid_mask", error.Code);
        Assert.DoesNotContain("PRIVATE", error.Message, StringComparison.Ordinal);
        Assert.Equal(mask, Assert.Single(task.Filters.Exclude));
    }

    [Fact]
    public void Empty_duplicate_and_unknown_selections_fail()
    {
        var task = new TaskDefinition { Sources = [new()], DbServers = [new()] };
        Assert.Throws<TemplateException>(() => TemplateAuthor.FromTask(task, "Plan", [], [], false));
        foreach (int[] invalid in new int[][] { [-1], [1], [0, 0] })
        {
            Assert.Throws<TemplateException>(() => TemplateAuthor.FromTask(task, "Plan", invalid, [0], false));
            Assert.Throws<TemplateException>(() => TemplateAuthor.FromTask(task, "Plan", [0], invalid, false));
        }
        task.Sources[0].Kind = "PRIVATE-unknown-source";
        Assert.Throws<TemplateException>(() => TemplateAuthor.FromTask(task, "Plan", [0], [], false));
        task.DbServers[0].Engine = "PRIVATE-unknown-engine";
        Assert.Throws<TemplateException>(() => TemplateAuthor.FromTask(task, "Plan", [], [0], false));
    }

    [Fact]
    public void Protected_references_cannot_be_downgraded_to_ordinary_slots()
    {
        var task = new TaskDefinition { Sources = [new()], DbServers = [new()] };
        Assert.False(TemplateAuthor.SupportsTask(new TaskDefinition()));
        Assert.True(TemplateAuthor.SupportsTask(task));
        void Reject()
        {
            Assert.False(TemplateAuthor.SupportsTask(task));
            Assert.Throws<TemplateException>(() => TemplateAuthor.FromTask(task, "Plan", [0], [0], false));
        }
        task.Application = new ApplicationReference("wordpress", "PRIVATE");
        Reject();
        task.Application = null;
        task.WorkspaceDatabaseId = "PRIVATE";
        Reject();
        task.WorkspaceDatabaseId = null;
        task.DbServers[0].WorkspaceInstanceId = "PRIVATE";
        Reject();
        task.DbServers[0].WorkspaceInstanceId = null;
        task.Sources[0].SnapshotGrantId = "PRIVATE";
        Reject();
        task.Sources[0].SnapshotGrantId = null;
        task.Sources[0].Kind = SourceKinds.Ssh;
        Reject();
    }
}
