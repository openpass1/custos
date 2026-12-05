using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class UnixPathProfileTests
{
    [Fact]
    public void A_local_volume_tests_the_actual_name_rules_and_removes_only_its_samples()
    {
        if (OperatingSystem.IsWindows() || CustosEdition.IsLegacy)
        {
            return;
        }
        using var temp = new TempFolder();
        string file = temp.Combine("A-é");
        File.WriteAllText(file, "keep");
        bool caseSensitive = !File.Exists(temp.Combine("a-é"));
        bool normalizedDistinct = !File.Exists(temp.Combine("A-e\u0301"));
        using var store = new LocalStore(temp.Path);
        var profile = store.GetPathLimits(probe: true, refresh: true, TestContext.Current.CancellationToken);
        Assert.True(profile.WriteTested);
        Assert.Equal(caseSensitive, profile.Limits.CaseSensitive);
        Assert.Equal(normalizedDistinct, profile.Limits.NormalizationSensitive);
        Assert.NotNull(profile.Limits.MaxPathUtf8);
        Assert.Null(profile.CleanupWarning);
        Assert.Equal(["keep"], Directory.GetFiles(temp.Path).Select(File.ReadAllText));
        Assert.Empty(Directory.GetDirectories(temp.Path));
        Assert.Equal(profile.Limits, store.GetPathLimits(cancellationToken: TestContext.Current.CancellationToken).Limits);
    }

    [Fact]
    public void A_known_but_detached_network_resource_does_not_create_a_backup_folder_on_the_parent_disk()
    {
        if (OperatingSystem.IsWindows() || CustosEdition.IsLegacy)
        {
            return;
        }
        using var temp = new TempFolder();
        string root = temp.Combine("offline-share");
        using var store = new LocalStore(root, DestinationKinds.Unc);
        Assert.Throws<StoreException>(store.CheckReady);
        Assert.Throws<StoreException>(() => store.GetPathLimits(probe: true, refresh: true, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(root));
        string share = temp.Combine("mounted");
        UnixMountGuard.Check(share, share, new(share, "cifs", "//nas/share", true), DestinationKinds.Local, null);
        Assert.Throws<StoreException>(() => UnixMountGuard.Check(share, share, new("/", "ext4", "disk", false), DestinationKinds.Local, null));
    }

    [Fact]
    public void Fstab_identifies_the_innermost_required_network_mount_by_complete_components()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        string[] entries =
        [
            "# //unused /tmp/no cifs defaults",
            "/dev/device /mnt/local ext4 defaults 0 0",
            "//files/nas /mnt/nas cifs _netdev 0 0",
            "host:/nested /mnt/nas/team\\040files nfs rw 0 0",
        ];
        Assert.Equal("/mnt/nas/team files", UnixMountGuard.ExpectedFromFstab("/mnt/nas/team files/copies", entries));
        Assert.Equal("/mnt/nas", UnixMountGuard.ExpectedFromFstab("/mnt/nas", entries));
        Assert.Null(UnixMountGuard.ExpectedFromFstab("/mnt/nas-local", entries));
    }

    [Fact]
    public void Unc_syntax_reaches_the_mount_session_on_Unix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var platform = new LocalBackupPlatform();
        var share = new TaskDestination { Kind = DestinationKinds.Unc, Path = @"\\nas\backups\example" };
        Assert.Equal(share.Path, DestinationStores.ResolveRoot(platform, share));
        share.Kind = DestinationKinds.Local;
        Assert.Throws<BackupException>(() => DestinationStores.ResolveRoot(platform, share));
    }

    [Fact]
    public void A_literal_backslash_counts_towards_one_Unix_component_and_only_a_Windows_namespace_rejects_it()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var unix = new FilePathLimits(MaxComponentUtf8: 8) { UsesWindowsNames = false };
        Assert.Null(unix.Problem("/a", @"a\b"));
        Assert.NotNull(unix.Problem("/a", @"1234\5678"));
        Assert.NotNull((unix with { UsesWindowsNames = true }).Problem("/a", @"a\b"));
        Assert.Null(unix.Problem("/a", "CON.txt"));
        Assert.NotNull((unix with { UsesWindowsNames = true }).Problem("/a", "CON.txt"));
    }

}
