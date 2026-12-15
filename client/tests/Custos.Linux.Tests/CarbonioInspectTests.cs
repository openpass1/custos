using System.Globalization;
using Custos.Core.Text;
using Custos.Linux.Cli;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class CarbonioInspectTests
{
    private const string PrimaryVolume = """
           Volume id: 1
                name: message1
                type: primaryMessage
                path: /opt/zextras/store
          compressed: false
             current: true
        """;

    private const string Log4jLifecycle = """
        2026-01-02T03:04:05.019616028Z main INFO Starting configuration org.apache.logging.log4j.core.config.builder.impl.BuiltConfiguration@1234abcd...
        2026-01-02T03:04:05.020633665Z main INFO Configuration org.apache.logging.log4j.core.config.builder.impl.BuiltConfiguration@1234abcd started.
        2026-01-02T03:04:05.021013087Z main INFO Stopping configuration org.apache.logging.log4j.core.config.DefaultConfiguration@abcd1234...
        2026-01-02T03:04:05.021165081Z main INFO Configuration org.apache.logging.log4j.core.config.DefaultConfiguration@abcd1234 stopped.
        """;

    [Fact]
    public async Task Inspect_help_does_not_require_a_service_or_installed_components()
    {
        Assert.Equal(0, await Commands.RunAsync(["application", "inspect", "--help"]));
        Assert.Contains("custos application inspect --carbonio", LinuxStrings.AppTaskHelp, StringComparison.Ordinal);
        Assert.Contains("--check-layout", LinuxStrings.AppTaskHelp, StringComparison.Ordinal);
        Assert.Equal(1, await Commands.RunAsync(["application", "inspect", "--carbonio", "--check-layout", "--output"]));
        if (!Native.IsRoot)
        {
            Assert.Equal(1, await Commands.RunAsync(["application", "inspect", "--carbonio", "--check-layout"]));
        }
        Assert.Contains("custos application inspect --carbonio", LinuxStrings.CliCarbonioUser, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_commands_and_options_return_a_request_error()
    {
        Assert.Equal(1, await Commands.RunAsync(["application", "inspect"]));
        Assert.Equal(1, await Commands.RunAsync(["application", "inspect", "--carbonio", "--unknown"]));
        Assert.Equal(1, await Commands.RunAsync(["application", "inspect", "--carbonio", "unexpected"]));
        Assert.Equal(1, await Commands.RunAsync(["carbonio", "backup", "--output", "/tmp/forbidden.tar.gz"]));
        Assert.Equal(1, await Commands.RunAsync(["application", "backup", "--carbonio", "--output", "/tmp/forbidden.tar.gz"]));
    }

    [Theory]
    [InlineData("ext4", 0, false)]
    [InlineData("xfs", 256L << 20, false)] // The planner reserves less than the entire group.
    [InlineData("ext4", 2L << 30, true)]
    public void Root_report_uses_actual_VFree_and_the_snapshot_reserve_estimate(string fs, long free, bool enough)
    {
        var mounts = new MountTable([new MountEntry(253, 3, "/", "/", fs, "/dev/dm-3")]);
        var root = new LogicalVolume("mail-vg", "root", 253, 3, 32L << 30, "-wi-ao----", free, 4L << 20, "/dev/dm-3");
        var other = root with { Group = "other", Minor = 1, GroupFree = 10L << 30 };
        using var output = new StringWriter(CultureInfo.InvariantCulture);

        Assert.Equal(enough, Commands.WriteRootVolume(mounts, [other, root], output));
        string report = output.ToString();
        Assert.Contains("mail-vg/root", report, StringComparison.Ordinal);
        Assert.Contains("VFree " + Sizes.Format(free), report, StringComparison.Ordinal);
        Assert.DoesNotContain("other", report, StringComparison.Ordinal);
        Assert.Equal(!enough, report.Contains(LinuxStrings.CliCarbonioReserve, StringComparison.Ordinal));
    }

    [Fact]
    public void Root_report_explains_unsupported_layouts_and_never_promises_a_live_fallback()
    {
        var mounts = new MountTable([new MountEntry(253, 3, "/", "/", "xfs", "/dev/dm-3")]);
        var thin = new LogicalVolume("vg", "thin", 253, 3, 32L << 30, "Vwi-a-tz--", 2L << 30, 4L << 20, "/dev/dm-3");
        using var output = new StringWriter(CultureInfo.InvariantCulture);

        Assert.False(Commands.WriteRootVolume(mounts, [], output));
        Assert.Contains(LinuxStrings.CliCarbonioRootFs, output.ToString(), StringComparison.Ordinal);
        Assert.False(Commands.WriteRootVolume(mounts, [thin], output));
        Assert.Contains(LinuxStrings.CliCarbonioClassic, output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(LinuxStrings.CliSnapUnsupported, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Volume_inventory_keeps_old_volumes_and_preserves_paths_verbatim()
    {
        string output = $"""
        {PrimaryVolume}

           Volume id: 2
                name: old secondary
                type: secondaryMessage
                path: /srv/old mail:2025/store
          compressed: true                 threshold: 4096 bytes
             current: false

           Volume id: 3
                name: index
                type: index
                path: /srv/mail index
          compressed: false
             current: true
        """;

        var volumes = CarbonioInventory.ParseVolumes(output);

        Assert.NotNull(volumes);
        Assert.Equal([(1, "primaryMessage", "/opt/zextras/store", true),
                      (2, "secondaryMessage", "/srv/old mail:2025/store", false),
                      (3, "index", "/srv/mail index", true)],
            volumes.OrderBy(volume => volume.Id).Select(volume => (volume.Id, volume.Type, volume.Path, volume.Current)));
    }

    [Fact]
    public void Volume_inventory_skips_Log4j_lifecycle_messages_before_the_records()
    {
        string output = $"""
        {Log4jLifecycle}
        {PrimaryVolume}

           Volume id: 2
                name: index1
                type: index
                path: /opt/zextras/index
          compressed: false
             current: true
        """;

        var volumes = CarbonioInventory.ParseVolumes(output);

        Assert.NotNull(volumes);
        Assert.Equal([(1, "primaryMessage", "/opt/zextras/store", true),
                      (2, "index", "/opt/zextras/index", true)],
            volumes.Select(volume => (volume.Id, volume.Type, volume.Path, volume.Current)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n\t")]
    [InlineData(Log4jLifecycle)]
    [InlineData("Error occurred: Admin interface is unavailable")]
    public void Missing_volume_records_are_rejected(string output)
    {
        Assert.Null(CarbonioInventory.ParseVolumes(output));
    }

    [Theory]
    [InlineData("2026-12-09T08:18:50.871323911Z main INFO Unexpected status")]
    [InlineData("2026-12-09T08:18:50.871323911Z main ERROR Starting configuration failed")]
    [InlineData("Error occurred: Admin interface is unavailable")]
    public void Unexpected_messages_invalidate_a_listing_even_after_a_valid_volume(string line)
    {
        string output = $"{Log4jLifecycle}\n{PrimaryVolume}\n{line}";

        Assert.Null(CarbonioInventory.ParseVolumes(output));
    }

    [Theory]
    [InlineData("Volume id: 1", "Volume id: invalid")]
    [InlineData("type: primaryMessage", "type: unknown")]
    [InlineData("type: primaryMessage", "")]
    [InlineData("path: /opt/zextras/store", "path:")]
    [InlineData("path: /opt/zextras/store", "path: store/relative")]
    [InlineData("current: true", "")]
    [InlineData("current: true", "current: invalid")]
    public void Invalid_volume_records_are_rejected(string line, string replacement)
    {
        string output = PrimaryVolume.Replace(line, replacement, StringComparison.Ordinal);

        Assert.Null(CarbonioInventory.ParseVolumes(output));
    }

    [Fact]
    public void A_truncated_record_invalidates_a_listing_even_after_a_valid_volume()
    {
        string output = $"""
        {PrimaryVolume}

           Volume id: 2
                name: truncated
                type: index
        """;

        Assert.Null(CarbonioInventory.ParseVolumes(output));
    }

    [Fact]
    public void Duplicate_volume_ids_invalidate_the_listing()
    {
        string duplicate = PrimaryVolume.Replace("/opt/zextras/store", "/srv/old-store", StringComparison.Ordinal);
        string output = $"{PrimaryVolume}\n\n{duplicate}";

        Assert.Null(CarbonioInventory.ParseVolumes(output));
    }

    [Fact]
    public void Volume_report_resolves_symlinks_and_prints_only_local_mount_devices()
    {
        string localMount = TestPlace.NewFolder("carbonio-local-mount");
        string networkMount = TestPlace.NewFolder("carbonio-network-mount");
        string store = Directory.CreateDirectory(Path.Combine(localMount, "store")).FullName;
        string alias = Path.Combine(TestPlace.NewFolder("carbonio-alias"), "store-link");
        Directory.CreateSymbolicLink(alias, store);
        const string networkSource = "backup.internal.example:/private-share";
        var mounts = new MountTable([
            new MountEntry(8, 1, "/", localMount, "ext4", "/dev/mapper/carbonio"),
            new MountEntry(0, 51, "/", networkMount, "nfs4", networkSource),
        ]);
        using var output = new StringWriter(CultureInfo.InvariantCulture);

        bool located = Commands.WriteVolumes([
            new CarbonioVolume(1, "primaryMessage", alias, true),
            new CarbonioVolume(2, "secondaryMessage", networkMount, false),
        ], mounts, output);

        string report = output.ToString();
        Assert.True(located, report);
        Assert.Contains(alias, report, StringComparison.Ordinal);
        Assert.Contains($"{localMount} (ext4, /dev/mapper/carbonio)", report, StringComparison.Ordinal);
        Assert.Contains($"{networkMount} (nfs4)", report, StringComparison.Ordinal);
        Assert.DoesNotContain(networkSource, report, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unavailable_old_volume_makes_the_report_incomplete_and_keeps_other_volumes()
    {
        string mount = TestPlace.NewFolder("carbonio-mail-mount");
        string unavailable = Path.Combine(mount, "old-store");
        string store = Directory.CreateDirectory(Path.Combine(mount, "store")).FullName;
        var mounts = new MountTable([new MountEntry(8, 1, "/", mount, "xfs", "/dev/sda1")]);
        using var output = new StringWriter(CultureInfo.InvariantCulture);

        bool located = Commands.WriteVolumes([
            new CarbonioVolume(1, "primaryMessage", unavailable, false),
            new CarbonioVolume(2, "primaryMessage", store, true),
        ], mounts, output);

        string report = output.ToString();
        Assert.False(located);
        Assert.Contains(unavailable, report, StringComparison.Ordinal);
        Assert.Contains(LinuxStrings.CliCarbonioMissingPath, report, StringComparison.Ordinal);
        Assert.Contains(store, report, StringComparison.Ordinal);
        Assert.Contains($"{mount} (xfs, /dev/sda1)", report, StringComparison.Ordinal);
    }

    [Fact]
    public void A_separate_mailstore_mount_is_visible_but_cannot_be_covered_by_the_root_snapshot()
    {
        string store = TestPlace.NewFolder("carbonio-separate-store");
        var mounts = new MountTable([
            new MountEntry(253, 1, "/", "/", "ext4", "/dev/dm-1"),
            new MountEntry(253, 2, "/", store, "xfs", "/dev/dm-2"),
        ]);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        Assert.False(Commands.WriteVolumes([new CarbonioVolume(1, "primaryMessage", store, true)], mounts, output));
        Assert.Contains(LinuxStrings.Format(LinuxStrings.CliCarbonioOtherMount, store), output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Volume_report_neutralizes_terminal_controls_in_local_paths_and_devices()
    {
        string directory = Directory.CreateDirectory(Path.Combine(TestPlace.NewFolder("carbonio-unsafe"), "store\u202e")).FullName;
        var mounts = new MountTable([new MountEntry(8, 1, "/", directory, "xfs", "/dev/sda1\u001b[0m")]);
        using var output = new StringWriter(CultureInfo.InvariantCulture);

        Assert.True(Commands.WriteVolumes([new CarbonioVolume(1, "primaryMessage", directory, true)], mounts, output));
        string report = output.ToString();
        Assert.DoesNotContain('\u202e', report);
        Assert.DoesNotContain('\u001b', report);
        Assert.Contains("store?", report, StringComparison.Ordinal);
        Assert.Contains("/dev/sda1?[0m", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Package_inventory_keeps_only_installed_carbonio_packages_and_relevant_dependencies()
    {
        const string output =
            "installed\tcarbonio-appserver\t1:26.9.0-1\n" +
            "installed\tcarbonio-storages-ce\t3.2.0\n" +
            "installed\tservice-discover-server\t1.20.2-1\n" +
            "installed\tservice-discover-agent\t1.20.2-1\n" +
            "installed\tpostgresql-16\t16.10-1.pgdg24.04+1\n" +
            "installed\tpostgresql16-server\t16.10-1PGDG.rhel9\n" +
            "config-files\tcarbonio-files-ce\t1.0.0\n" +
            "not-installed\tcarbonio-directory-server\t26.9.0\n" +
            "installed\tpostgresql-client-16\t16.10\n" +
            "installed\tservice-discover-base\t1.20.2\n" +
            "installed\tcurl\t8.14.1\n";

        var packages = CarbonioInventory.ParsePackages(output).ToDictionary(package => package.Key, package => package.Value);

        Assert.Equal(6, packages.Count);
        Assert.Equal("1:26.9.0-1", packages["carbonio-appserver"]);
        Assert.Equal("3.2.0", packages["carbonio-storages-ce"]);
        Assert.Equal("1.20.2-1", packages["service-discover-server"]);
        Assert.Equal("1.20.2-1", packages["service-discover-agent"]);
        Assert.Equal("16.10-1.pgdg24.04+1", packages["postgresql-16"]);
        Assert.Equal("16.10-1PGDG.rhel9", packages["postgresql16-server"]);
    }
}
