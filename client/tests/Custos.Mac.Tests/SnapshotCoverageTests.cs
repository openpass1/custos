using Custos.Service.Platform;

namespace Custos.Mac.Tests;

/// <summary>APFS coverage and mounted device checks, using a synthetic /sbin/mount listing.</summary>
public sealed class SnapshotCoverageTests
{
    private const string Mounts = """
        /dev/disk1s1s1 on / (apfs, sealed, local, read-only)
        /dev/disk1s5 on /System/Volumes/Data (apfs, local)
        /dev/disk2s1 on /Volumes/USB (apfs, local)
        /dev/disk3s1 on /Users/anna/External Files (apfs, local)
        com.apple.TimeMachine.2026-01-01-120000.local@/dev/disk1s5 on /private/tmp/Custos Test/snapshot (apfs, local, read-only)
        """;

    [Theory]
    [InlineData("/Users/anna/notes.txt", "/view/Users/anna/notes.txt")]
    [InlineData("/private/tmp/files", "/view/private/tmp/files")]
    [InlineData("/tmp/files", "/view/private/tmp/files")]
    [InlineData("/etc/hosts", "/view/private/etc/hosts")]
    [InlineData("/var/log", "/view/private/var/log")]
    [InlineData("/System/Volumes/Data", "/view")]
    [InlineData("/System/Volumes/Data/Users/anna", "/view/Users/anna")]
    public void Data_volume_sources_are_mapped_relative_to_the_snapshot(string source, string expected)
    {
        Assert.True(ShadowCopies.IsOnDataVolume(source));
        Assert.Equal(expected, ShadowCopies.InSnapshot("/view", source));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/Volumes")]
    [InlineData("/Volumes/USB/files")]
    [InlineData("/System/Volumes/Data/Volumes/USB/files")]
    [InlineData("/System/Volumes/Data/volumes/USB/files")]
    [InlineData("//Users/share")]
    [InlineData("/Users/../Volumes/USB/files")]
    [InlineData("/UsersOther")]
    public void External_network_and_system_paths_are_not_claimed_as_Data(string source) =>
        Assert.False(ShadowCopies.IsOnDataVolume(source));

    [Fact]
    public void Only_the_exact_mount_is_accepted_including_when_tmp_is_an_alias()
    {
        Assert.Equal("/dev/disk1s5", ShadowCopies.DeviceAt(Mounts, "/System/Volumes/Data"));
        Assert.Equal("com.apple.TimeMachine.2026-01-01-120000.local@/dev/disk1s5", ShadowCopies.DeviceAt(Mounts, "/tmp/Custos Test/snapshot"));
        Assert.Null(ShadowCopies.DeviceAt(Mounts, "/private/tmp/Custos Test"));
        Assert.Null(ShadowCopies.DeviceAt(string.Empty, "/System/Volumes/Data"));
    }

    [Theory]
    [InlineData("/Users")]
    [InlineData("/Users/anna/External Files")]
    [InlineData("/System/Volumes/Data/Users/anna/External Files/mail")]
    [InlineData("/System/Volumes/Data")]
    public void A_mount_over_Data_cannot_be_substituted_with_the_hidden_files_below_it(string source) =>
        Assert.Equal("/Users/anna/External Files", ShadowCopies.OverlappingMount(Mounts, [source]));

    [Fact]
    public void Other_mounts_do_not_prevent_covering_the_selected_Data_paths() =>
        Assert.Null(ShadowCopies.OverlappingMount(Mounts, ["/Users/anna/External Files Archive", "/Users/bob", "/Volumes/USB"]));
}
