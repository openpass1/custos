extern alias SshHelper;

using System.Text;
using System.Text.Json;
using Custos.Core.Ipc;
using Custos.Core.Remote;
using Custos.Service.Agent;
using Entry = SshHelper::Custos.Helper.Program;
using HelperMount = SshHelper::Custos.Service.Platform.MountEntry;
using HelperScope = SshHelper::Custos.Core.Remote.SnapshotScope;
using HelperStatus = SshHelper::Custos.Core.Remote.SnapshotStatus;
using HelperTable = SshHelper::Custos.Service.Platform.MountTable;
using Inspection = SshHelper::Custos.Helper.WordPressInspection;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Wire = SshHelper::Custos.Core.Remote.SnapshotApplications;

namespace Custos.Linux.Tests;

public sealed class HelperApplicationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Socket = "/run/mysqld/mysqld.sock";
    private const string Id = "1234567890abcdef0123456789abcdef";
    private const string Config = """
        <?php
        define('DB_NAME', 'office');
        define('DB_HOST', 'localhost:/run/mysqld/mysqld.sock');
        define('DB_PASSWORD', 'private-value');
        if (!defined('ABSPATH')) { define('ABSPATH', __DIR__ . '/'); }
        """;
    private static Policy Site()
    {
        string root = TestPlace.NewFolder("helper-wp");
        Directory.CreateDirectory(root + "/wp-content/uploads");
        File.WriteAllText(root + "/wp-config.php", Config);
        return new Policy("/tmp", root, "ext4", "test-origin", 16, 60)
        {
            Scope = new HelperScope([root], [], "mariadb", 3306, ["other", "office"]),
            DatabaseIds = [new string('a', 64), new string('b', 64)],
        };
    }

    [Fact]
    public void One_fixed_command_returns_positions_only_for_a_matching_database()
    {
        Assert.True(Entry.Allowed([Id], SnapshotApplications.Command));
        Assert.False(Entry.Allowed([Id], SnapshotApplications.Command + " /other"));
        Assert.False(Entry.Allowed([Id, "/other"], SnapshotApplications.Command));
        var site = Site();
        byte[] pin = new byte[32];
        var scope = SnapshotScope.Decode(site.Scope!.Encode());
        var data = Wire.Encode(pin, site.Scope, Inspection.Inspect(site, () => Socket, Token));
        Assert.Equal(SnapshotApplications.Size(scope), data.Length);
        Assert.Equal(new HelperApplication("matched", 1, true), Assert.Single(SnapshotApplications.Decode(data, pin, scope)));
        Assert.DoesNotContain("private-value", Encoding.UTF8.GetString(data), StringComparison.Ordinal);
        Assert.DoesNotContain(site.Root, Encoding.UTF8.GetString(data), StringComparison.Ordinal);
        Assert.Equal("database", Assert.Single(Inspection.Inspect(site, () => "/different.sock", Token)).State);
        Directory.CreateDirectory(site.Root + "/media");
        File.AppendAllText(site.Root + "/wp-config.php", "define('UPLOADS', 'media');");
        Assert.False(Assert.Single(Inspection.Inspect(site, () => Socket, Token)).DefaultUploads);
    }

    [Theory]
    [InlineData("office", "unapproved", "unapproved")]
    [InlineData("localhost:/run/mysqld/mysqld.sock", "localhost", "database")]
    [InlineData("localhost:/run/mysqld/mysqld.sock", "/run/mysqld/mysqld.sock", "database")]
    [InlineData("localhost:/run/mysqld/mysqld.sock", ":/run/mysqld/mysqld.sock", "database")]
    [InlineData("localhost:/run/mysqld/mysqld.sock", "remote.example:3306", "database")]
    [InlineData("localhost:/run/mysqld/mysqld.sock", "localhost:3410:/run/mysqld/mysqld.sock", "database")]
    [InlineData("__DIR__ . '/'", "'/other-site/'", "outside")]
    [InlineData("<?php", "<?php define('WP_CONTENT_DIR', '/other-site/content');", "outside")]
    [InlineData("<?php", "<?php define('UPLOADS', '../other-site');", "unsafe")]
    [InlineData("<?php", "<?php include '/other-site/config.php';", "unsafe")]
    public void A_different_site_or_database_cannot_supply_a_new_source(string from, string to, string expected)
    {
        var site = Site();
        File.WriteAllText(site.Root + "/wp-config.php", Config.Replace(from, to, StringComparison.Ordinal));
        var row = Assert.Single(Inspection.Inspect(site, () => throw new InvalidOperationException(), Token));
        Assert.Equal(expected, row.State);
        Assert.Equal(-1, row.DatabaseIndex);
        Assert.False(row.DefaultUploads);
    }

    [Fact]
    public void No_probe_under_exclusions_and_no_search_for_another_site()
    {
        var site = Site();
        string second = TestPlace.NewFolder("other-wp");
        Directory.CreateDirectory(second + "/nested");
        File.WriteAllText(second + "/nested/wp-config.php", Config);
        foreach (string mask in new[] { "wp-config.php", "*config.???", "wp-content/uploads", "private/*" })
        {
            var scope = site.Scope! with { Roots = [site.Root, second], Excludes = [site.Root + "/" + mask] };
            var rows = Inspection.Inspect(site with { Scope = scope }, () => throw new InvalidOperationException(), Token);
            Assert.Equal(["excluded", "missing"], rows.Select(row => row.State));
        }

        var sqlite = site with
        {
            Scope = new HelperScope([site.Root], [], "sqlite", 0, [site.Root + "/db.sqlite"]),
            DatabaseIds = [new string('a', 64)],
        };
        Assert.Equal("excluded", Assert.Single(Inspection.Inspect(sqlite, () => throw new InvalidOperationException(), Token)).State);
    }

    [Fact]
    public void Redirected_config_hard_links_and_nested_upload_volume_are_refused()
    {
        var site = Site();
        string alternate = TestPlace.NewFolder("other") + "/wp-config.php";
        string config = site.Root + "/wp-config.php";
        File.Move(config, alternate);
        File.CreateSymbolicLink(config, alternate);
        Assert.Equal("unsafe", Assert.Single(Inspection.Inspect(site, () => Socket, Token)).State);
        File.Delete(config);
        File.CreateHardLink(config, alternate);
        Assert.Equal("unsafe", Assert.Single(Inspection.Inspect(site, () => Socket, Token)).State);
        File.Delete(config);
        File.Move(alternate, config);
        string uploads = site.Root + "/wp-content/uploads";
        Directory.Delete(uploads);
        Directory.CreateSymbolicLink(uploads, Path.GetDirectoryName(alternate)!);
        Assert.Equal("unsafe", Assert.Single(Inspection.Inspect(site, () => Socket, Token)).State);

        var root = new HelperMount(253, 0, "/", "/tmp", "ext4", "/dev/test") { MountId = 32 };
        var other = new HelperMount(253, 1, "/", uploads, "ext4", "/dev/other") { MountId = 33 };
        var error = Assert.Throws<IOException>(() => site.CheckMount(new HelperTable([root, other])));
        Assert.Equal(HelperStatus.MixedVolumes, error.Data[typeof(HelperStatus)]);
    }

    [Fact]
    public void Panel_inspection_accepts_only_the_existing_reference_and_projects_no_secrets_or_tasks()
    {
        string actor = new('a', 64);
        var body = JsonSerializer.SerializeToElement(new { action = "inspect", operator_id = actor, connection_id = Id });
        Assert.True(AgentService.TryReadHelper(body, out var request, out var principal, out var selection));
        Assert.Equal("inspect", request.Action);
        Assert.Equal(Id, request.ConnectionId);
        Assert.Equal(actor, principal);
        Assert.Null(selection);
        var extra = JsonSerializer.SerializeToElement(new { action = "inspect", operator_id = actor, connection_id = Id, destination = "/new" });
        Assert.False(AgentService.TryReadHelper(extra, out _, out _, out _));
        var data = AgentService.HelperReply("inspect", new HelperResult
        {
            Ok = true, Connection = new() { Id = Id, Confirmed = true, CredentialId = "secret" },
            Applications = [new("database")], Confirmation = "secret", InstallBlock = "secret",
        }, null);
        Assert.DoesNotContain("secret", data.ToString(), StringComparison.Ordinal);
        Assert.Equal(-1, data.GetProperty("applications")[0].GetProperty("database_index").GetInt32());
        Assert.False(data.GetProperty("applications")[0].GetProperty("default_uploads").GetBoolean());
    }
}
