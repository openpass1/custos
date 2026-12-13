using Custos.Core.Backup;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

/// <summary>All devices, listings and mount records in these tests are synthetic.</summary>
public sealed class SnapshotCoverageTests
{
    private static readonly MountEntry Data = new(0, 30, "/@data", "/srv", "btrfs", "/dev/fake") { MountId = 50 };
    private static readonly LogicalVolume Snapshot = new("vg", "copy", 253, 4, 4096, "swi-a-s---", 0, 4096, null);

    [Theory]
    [InlineData("/srv", true)]
    [InlineData("/srv/mail", true)]
    [InlineData("/srv/mail/inbox", true)]
    [InlineData("/srv/mail/inbox/message", true)]
    [InlineData("/srv/mailing", false)]
    [InlineData("/srv/site", false)]
    public void Readiness_and_live_fallback_agree_for_each_source_on_the_same_btrfs_volume(string source, bool exposed)
    {
        const string listing = """
            ID 260 gen 40 top level 256 path @data/mail/inbox
            ID 261 gen 40 top level 260 path <FS_TREE>/@data/mail/inbox/inner
            ID 262 gen 40 top level 256 path @data/.custos-snap-1a2b3c4d-0
            ID 263 gen 40 top level 256 path @data/site/hidden
            """;
        var overlay = new MountEntry(8, 1, "/", "/srv/site", "ext4", "/dev/other");
        var table = new MountTable([Data, overlay]);
        var entry = new SnapshotReadiness { Mount = Data.MountPoint, Method = SnapshotMethods.Btrfs, State = SnapshotStates.Ok };

        SnapshotCheck.CheckNested(entry, listing, Data, table, [source]);

        var selected = ShadowCopies.NestedSubvolumes(listing, Data, table, [source]);
        if (exposed)
        {
            Assert.Equal("/srv/mail/inbox", Assert.Single(selected));
            Assert.Equal(SnapshotStates.Unsupported, entry.State);
            Assert.Contains("/srv/mail/inbox", entry.Detail, StringComparison.Ordinal);
            Assert.Equal(ShadowCopies.NestedNote(selected), entry.Detail);
        }
        else
        {
            Assert.Empty(selected);
            Assert.Equal(SnapshotStates.Ok, entry.State);
            Assert.Null(entry.Detail);
        }
    }

    [Theory]
    [InlineData("unexpected output")]
    [InlineData("ID -- gen 1 top level 5 path x")]
    [InlineData("ID 260 gen 40 top level 256 path ")]
    [InlineData("ID 260 gen 40 top level 256 path @data/../../other")]
    [InlineData("ID 260 gen 40 top level 256 path /other")]
    [InlineData("ID 260 gen 40 top level 256 path x\nnew line")]
    [InlineData("ID 260 gen 40 top level 256 path bad\uFFFDname")]
    public void An_ambiguous_subvolume_listing_is_not_complete_coverage(string listing)
    {
        var error = Assert.Throws<BackupException>(() => ShadowCopies.NestedSubvolumes(listing, Data, new MountTable([Data]), ["/srv"]));
        Assert.Contains("/srv", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Significant_spaces_in_a_subvolume_name_are_preserved()
    {
        const string listing = "ID 260 gen 40 top level 256 path @data/Office Share \n";
        Assert.Equal("/srv/Office Share ", Assert.Single(ShadowCopies.NestedSubvolumes(listing, Data, new MountTable([Data]), ["/srv"])));
    }

    [Fact]
    public void A_btrfs_view_requires_the_snapshot_root_and_mount_identity()
    {
        var part = new VolumePart(Data, SnapshotMethods.Btrfs, null, null);
        const string snapshot = "/srv/.custos-snap-12345678-0";
        var mounted = Data with { Root = "/@data/.custos-snap-12345678-0", MountId = 80 };
        Assert.True(ShadowCopies.MatchesSnapshot(mounted, part, snapshot, null));
        Assert.False(ShadowCopies.MatchesSnapshot(mounted with { MountId = 0 }, part, snapshot, null));
        Assert.False(ShadowCopies.MatchesSnapshot(Data, part, snapshot, null));
        Assert.False(ShadowCopies.MatchesSnapshot(null, part, snapshot, null));
    }

    [Fact]
    public void A_zfs_subtree_cannot_be_substituted_with_the_whole_dataset()
    {
        var mount = new MountEntry(0, 11, "/mail", "/srv", "zfs", "pool/data") { MountId = 12 };
        var part = SnapshotPlan.Describe(mount, [], null);
        Assert.False(part.CanSnapshot);
        Assert.Equal(SnapshotMethods.Zfs, part.Method);
        Assert.Contains("pool/data", part.Problem, StringComparison.Ordinal);
        Assert.Equal(SnapshotStates.Unsupported, SnapshotCheck.Evaluate(part, new Dictionary<string, SnapshotUsage>()).State);

        const string name = "pool/data@custos-snap-12345678";
        var root = mount with { Root = "/" };
        var full = new VolumePart(root, SnapshotMethods.Zfs, null, null);
        Assert.True(ShadowCopies.MatchesSnapshot(root with { Source = name }, full, name, null));
        Assert.False(ShadowCopies.MatchesSnapshot(root, full, name, null));
        Assert.False(ShadowCopies.MatchesSnapshot(mount with { Source = name }, full, name, null));
    }

    [Theory]
    [InlineData("swi-a-s---", false, true)]
    [InlineData("Vwi-aotz--", true, true)]
    [InlineData("swi-I-s---", false, false)]
    [InlineData("swi-s-s---", false, false)]
    [InlineData("Vwi-aotzD-", true, false)]
    [InlineData("Vwi-aotz--", false, false)]
    [InlineData("-wi-a-----", false, false)]
    [InlineData("", true, false)]
    public void Only_an_active_healthy_snapshot_of_the_expected_kind_is_trusted(string attributes, bool thin, bool valid)
    {
        var volume = Snapshot with { Attributes = attributes };
        Assert.Equal(valid, ShadowCopies.ActiveSnapshot(volume, thin));
        Assert.False(ShadowCopies.ActiveSnapshot(volume with { Major = -1 }, thin));
        Assert.False(ShadowCopies.ActiveSnapshot(null, thin));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(double.NaN, false)]
    [InlineData(-1d, false)]
    [InlineData(0d, true)]
    [InlineData(99.9, true)]
    [InlineData(100d, false)]
    [InlineData(101d, false)]
    public void A_classic_snapshot_needs_a_valid_usage_measurement_below_capacity(double? percent, bool valid) =>
        Assert.Equal(valid, ShadowCopies.HasRoom(percent));

    [Fact]
    public void A_bound_lvm_snapshot_requires_its_own_device_and_the_correct_subtree()
    {
        var source = new MountEntry(253, 2, "/data", "/srv", "xfs", "/dev/vg/data") { MountId = 41 };
        var part = new VolumePart(source, SnapshotMethods.Lvm, Snapshot, null);
        var actual = source with { Minor = 4, MountId = 50, Source = "/dev/vg/copy" };
        Assert.True(ShadowCopies.MatchesSnapshot(actual, part, actual.Source, Snapshot));
        Assert.False(ShadowCopies.MatchesSnapshot(source, part, actual.Source, Snapshot));
        Assert.False(ShadowCopies.MatchesSnapshot(actual with { Root = "/" }, part, actual.Source, Snapshot));
    }

    [Fact]
    public void Free_space_in_a_volume_group_is_not_the_headroom_of_a_thin_pool()
    {
        var source = new MountEntry(253, 2, "/", "/srv", "xfs", "/dev/vg/data");
        var thin = Snapshot with { Attributes = "Vwi-aotz--", GroupFree = 16384 };
        var part = new VolumePart(source, SnapshotMethods.Lvm, thin, null);
        var entry = SnapshotCheck.Evaluate(part, new Dictionary<string, SnapshotUsage>());
        Assert.Null(entry.FreeBytes);
    }
}
