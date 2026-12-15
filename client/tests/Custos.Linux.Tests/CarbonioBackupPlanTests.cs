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
    public void Fingerprint_tracks_stable_sources_even_when_merged_into_one_archive_root()
    {
        string home = TestPlace.NewFolder("carbonio-plan");
        string current = Directory.CreateDirectory(Path.Combine(home, "store")).FullName;
        string old = Directory.CreateDirectory(Path.Combine(home, "retired")).FullName;
        string alternative = Directory.CreateDirectory(Path.Combine(home, "alternative")).FullName;
        CarbonioVolume[] mail = [new(1, "primaryMessage", current, true), new(2, "primaryMessage", old, false)];
        var packages = new Dictionary<string, string> { ["carbonio-files-db"] = "1.0", ["postgresql-16"] = "16.16" };
        var databases = new CarbonioDatabasePaths.Layout([home], [home], [home], "123", 5432, ["carbonio-files-db", "backup"]);

        CarbonioBackupPlan Plan(string uuid = "first", long free = 1L << 30, string id = "123") =>
            CarbonioBackupPlan.Create("mail.example.test", mail, packages, databases with { PostgresId = id }, [home],
                paths => CarbonioBackupPlan.SelectVolume(paths, new MountTable([new MountEntry(253, 0, "/", "/", "xfs", "/dev/dm-0")]),
                    [Origin(free)], null, false), _ => uuid);

        var plan = Plan();
        Assert.Equal(new[] { home }, plan.ArchivePaths);
        Assert.Matches("^[A-F0-9]{64}$", plan.Fingerprint);
        Assert.Contains("primaryMessage #2 (old) " + old, plan.Components);
        Assert.Contains("package postgresql-16 16.16", plan.Components);
        File.WriteAllText(Path.Combine(current, "new.msg"), "secret mail");
        Array.Reverse(mail);
        Assert.Equal(plan.Fingerprint, Plan(free: 0).Fingerprint);
        Assert.NotEqual(plan.Fingerprint, Plan(uuid: "replaced").Fingerprint);
        Assert.NotEqual(plan.Fingerprint, Plan(id: "234").Fingerprint);
        Assert.Contains("PostgreSQL database backup", plan.Components);
        databases = databases with { Databases = ["carbonio-files-db"] };
        Assert.NotEqual(plan.Fingerprint, Plan().Fingerprint);
        databases = databases with { Databases = ["backup", "carbonio-files-db"] };
        Assert.Equal(plan.Fingerprint, Plan().Fingerprint);
        packages["postgresql-16"] = "16.17";
        Assert.NotEqual(plan.Fingerprint, Plan().Fingerprint);
        packages["postgresql-16"] = "16.16";
        mail[0] = mail[0] with { Path = alternative };
        Assert.NotEqual(plan.Fingerprint, Plan().Fingerprint);
        mail[0] = mail[0] with { Current = true };
        Assert.Throws<IOException>(() => Plan());
        mail[0] = mail[0] with { Current = false, Path = Path.Combine(home, "missing") };
        Assert.Throws<IOException>(() => Plan());
        Directory.CreateSymbolicLink(mail[0].Path, current);
        Assert.Throws<IOException>(() => Plan());
    }

    [Fact]
    public void A_changed_intermediate_link_is_detected_in_the_snapshot_and_on_the_host()
    {
        string home = TestPlace.NewFolder("carbonio-plan-link");
        string store = Directory.CreateDirectory(Path.Combine(home, "store")).FullName;
        string link = Path.Combine(home, "mail");
        Directory.CreateSymbolicLink(link, "store");
        var source = new VolumePart(new MountEntry(253, 0, "/", "/", "ext4", "/dev/dm-0"), "lvm", Origin(2L << 30), null);
        CarbonioBackupPlan Plan() =>
            CarbonioBackupPlan.Create("mail.example.test", [new(1, "primaryMessage", link, true)], new Dictionary<string, string>(),
                new CarbonioDatabasePaths.Layout([home], [home], [home], "123", 5432, ["carbonio-files-db", "backup"]), [home], _ => source, _ => "id");
        var original = Plan();
        string snap = TestPlace.NewFolder("carbonio-plan-snap");
        Directory.CreateDirectory(Path.Combine(snap, store[1..]));
        string shadow = Path.Combine(snap, link[1..]);
        Directory.CreateSymbolicLink(shadow, "store");
        original.ConfirmSnapshotPaths(snap);
        Directory.Delete(shadow);
        Directory.CreateSymbolicLink(shadow, store);
        Assert.Throws<IOException>(() => original.ConfirmSnapshotPaths(snap));
        Directory.Delete(link);
        Directory.CreateSymbolicLink(link, store);
        Assert.NotEqual(original.Fingerprint, Plan().Fingerprint);
        Plan().ConfirmSnapshotPaths(snap);
    }

    [Fact]
    public void A_cancelled_discovery_does_not_invoke_vendor_tools()
    {
        Assert.Throws<OperationCanceledException>(() =>
            CarbonioBackupPlan.Discover(TextWriter.Null, checkSpace: false, new CancellationToken(true)));
    }
}
