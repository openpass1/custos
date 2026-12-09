using Custos.Linux.Cli;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class CarbonioBackupPlanTests
{
    private static LogicalVolume Origin(long free) => new("mail-vg", "root", 253, 0,
        16L << 30, "-wi-ao----", free, 4L << 20, "/dev/mapper/mail--vg-root");

    [Theory]
    [InlineData("mail.example.test\nMAIL.example.test.\n", true)]
    [InlineData("mail.example.test\nmail.example.test\nldap.example.test", false)]
    [InlineData("mail.example.test\nother.example.test", false)]
    [InlineData("mail.example.test", false)]
    public void Backup_requires_one_registered_server_matching_the_local_node(string output, bool local)
    {
        Assert.Equal(local, CarbonioInventory.IsSingleServer(output));
    }

    [Theory]
    [InlineData("ext4")]
    [InlineData("xfs")]
    public void One_root_snapshot_includes_mail_and_databases(string fs)
    {
        var root = new MountEntry(253, 0, "/", "/", fs, "/dev/dm-0");
        var plan = CarbonioBackupPlan.SelectVolume(["/opt/zextras", "/var/lib/pgsql/16/data"], new MountTable([root]), [Origin(2L << 30)], null, true);
        Assert.True(plan.CanSnapshot);
        Assert.True(plan.Extents > 0);
        Assert.Equal("mail-vg/root", plan.Volume!.FullName);
    }

    [Theory]
    [InlineData("Vwi-a-tz--")]
    [InlineData("rwi-a-r---")]
    [InlineData("mwi-a-m---")]
    public void Readiness_and_capture_require_a_supported_origin(string attributes)
    {
        var root = new MountEntry(253, 0, "/", "/", "xfs", "/dev/dm-0");
        var origin = Origin(2L << 30) with { Attributes = attributes };
        Assert.Throws<IOException>(() => CarbonioBackupPlan.SelectVolume(["/opt/zextras"], new MountTable([root]), [origin], null, true));
    }

    [Fact]
    public void No_free_extents_fails_readiness_and_defers_the_final_backup_measurement_until_recovery()
    {
        var root = new MountEntry(253, 0, "/", "/", "ext4", "/dev/dm-0");
        var mounts = new MountTable([root]);
        Assert.Throws<IOException>(() => CarbonioBackupPlan.SelectVolume(["/opt/zextras"], mounts, [Origin(0)], null, true));
        Assert.False(CarbonioBackupPlan.SelectVolume(["/opt/zextras"], mounts, [Origin(0)], null, false).CanSnapshot);
    }

    [Theory]
    [InlineData("/opt/zextras/store", "nfs4")]
    [InlineData("/opt", "xfs")]
    [InlineData("/opt/zextras/store", "ext4")]
    public void A_nested_mount_or_bind_even_on_the_same_device_cannot_be_read_from_the_root_snapshot(string point, string fs)
    {
        var root = new MountEntry(253, 0, "/", "/", "ext4", "/dev/dm-0");
        var nested = new MountEntry(253, 0, "/other", point, fs, "/dev/dm-0");
        var error = Assert.Throws<IOException>(() =>
            CarbonioBackupPlan.SelectVolume(["/opt/zextras"], new MountTable([root, nested]), [Origin(2L << 30)], null, true));
        Assert.Contains("/opt/zextras", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_relocated_volume_preserves_intermediate_links_and_canonical_data_only_once()
    {
        string work = TestPlace.NewFolder("carbonio-relocated");
        string data = Directory.CreateDirectory(Path.Combine(work, "data")).FullName;
        string store = Directory.CreateDirectory(Path.Combine(data, "store")).FullName;
        string alias = Path.Combine(work, "older");
        string link = Path.Combine(work, "mail");
        Directory.CreateSymbolicLink(alias, "data");
        Directory.CreateSymbolicLink(link, "older");
        var paths = CarbonioBackupPlan.ArchiveRoots([Path.Combine(link, "store"), data, store]);

        Assert.Equal(3, paths.Count);
        Assert.Contains(link, paths);
        Assert.Contains(alias, paths);
        Assert.Contains(data, paths);
    }

    [Fact]
    public void Output_stays_outside_the_sources_and_replacing_is_explicit()
    {
        string work = TestPlace.NewFolder("carbonio-output");
        string source = Directory.CreateDirectory(Path.Combine(work, "mail")).FullName;
        string alias = Path.Combine(work, "link");
        Directory.CreateSymbolicLink(alias, source);
        var root = new MountEntry(253, 0, "/", "/", "ext4", "/dev/dm-0");
        var part = CarbonioBackupPlan.SelectVolume([source], new MountTable([root]), [Origin(2L << 30)], null, true);
        var plan = new CarbonioBackupPlan(part, [source], [source]);
        Assert.Throws<IOException>(() => plan.Output(Path.Combine(alias, "self.tar.gz"), true));
        string external = Path.Combine(work, "current.tar.gz");
        File.WriteAllText(external, "last complete backup");
        Assert.Throws<IOException>(() => plan.Output(external, false));
        Assert.Equal(external, plan.Output(external, true));
    }

    [Fact]
    public async Task Backup_help_and_invalid_arguments_do_not_start_probe_or_copy()
    {
        Assert.Equal(0, await Commands.RunAsync(["carbonio", "check", "--help"]));
        Assert.Equal(0, await Commands.RunAsync(["carbonio", "backup", "--help"]));
        Assert.Equal(1, await Commands.RunAsync(["carbonio", "backup", "--replace"]));
    }
}
