using System.Runtime.Versioning;
using System.Text;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class WindowsPathLimitTests
{
    [Theory]
    [InlineData(120)]
    [InlineData(143)]
    [InlineData(255)]
    [InlineData(300)]
    public void The_byte_limit_is_confirmed_by_two_alphabets(int budget)
    {
        var boundary = FilePathProbe.MeasureBoundary(255, (bytes, width) =>
        {
            string name = FilePathProbe.Name(bytes, width);
            Assert.Equal(bytes, Encoding.UTF8.GetByteCount(name));
            return bytes <= budget && name.Length <= 255;
        });
        Assert.Equal(budget, boundary.Utf8);
        Assert.Null(boundary.Utf16);
        Assert.Equal(Math.Min(budget, 255), boundary.AsciiAccepted);
    }

    [Theory]
    [InlineData(143)]
    [InlineData(255)]
    public void A_limit_in_code_units_is_not_reported_as_bytes(int budget)
    {
        var boundary = FilePathProbe.MeasureBoundary(255,
            (bytes, width) => FilePathProbe.Name(bytes, width).Length <= budget);
        Assert.Null(boundary.Utf8);
        Assert.Equal(budget, boundary.Utf16);
    }

    [Fact]
    public void A_server_counting_code_points_does_not_get_a_utf16_limit_from_BMP_samples()
    {
        var boundary = FilePathProbe.MeasureBoundary(255,
            (bytes, width) => FilePathProbe.Name(bytes, width).EnumerateRunes().Count() <= 143);
        Assert.Null(boundary.Utf16);
        Assert.Null(boundary.Utf8);
    }

    [Fact]
    public void An_accepted_sample_or_failed_unicode_control_is_not_a_measured_limit()
    {
        var all = FilePathProbe.MeasureBoundary(255, (_, _) => true);
        Assert.Equal(255, all.AsciiAccepted);
        Assert.Null(all.Utf16);
        Assert.Null(all.Utf8);
        var unclear = FilePathProbe.MeasureBoundary(255, (_, width) => width != 2);
        Assert.Null(unclear.Utf8);
        Assert.Null(unclear.Utf16);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_name_probe_uses_at_most_one_shallow_directory_and_keeps_confirmed_limits(bool leaveForeignFile)
    {
        // This integration case exercises the native Linux byte and Windows UTF-16 boundaries.
        // APFS can count Unicode code points and is covered by the independent sample tests above.
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return;
        }

        using var root = new TempFolder();
        string? created = null;
        void CreateChild(string path)
        {
            Assert.Null(created);
            Assert.Equal(root.Path, Path.GetDirectoryName(path));
            created = path;
            Directory.CreateDirectory(path);
            if (leaveForeignFile)
            {
                File.WriteAllText(Path.Combine(path, "already-occupied"), "keep");
            }
        }
        var declared = new FilePathLimits(MaxComponentUtf16: 255, MaxPathUtf16: 32767);
        var profile = FilePathProbe.Measure(root.Path, declared, CreateChild, [], TestContext.Current.CancellationToken);
        Assert.True(profile.WriteTested);
        Assert.True(profile.HasUnconfirmedLimits);
        Assert.Contains(Messages.PathProbeServerPathUnknown, profile.Details);
        Assert.DoesNotContain(Messages.PathProbeUnknown, profile.Details);
        Assert.Equal(declared.MaxPathUtf16, profile.Limits.MaxPathUtf16);
        Assert.Null(profile.Limits.MaxPathUtf8);
        Assert.NotNull(created);
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(255, profile.Limits.MaxComponentUtf8);
        }

        if (leaveForeignFile)
        {
            Assert.Equal("keep", File.ReadAllText(Path.Combine(created, "already-occupied")));
            Assert.NotNull(profile.CleanupWarning);
            Assert.Contains(Path.GetFileName(created), profile.CleanupWarning, StringComparison.Ordinal);
            Assert.DoesNotContain(root.Path, profile.CleanupWarning, StringComparison.Ordinal);
            Assert.Single(profile.Details, text => text == profile.CleanupWarning);
        }
        else
        {
            Assert.Null(profile.CleanupWarning);
            Assert.Empty(Directory.GetFileSystemEntries(root.Path));
        }
    }

    [Fact]
    public void A_native_error_with_a_long_path_reports_the_reason_without_repeating_the_path()
    {
        string objectPath = "sample" + new string('x', 4090);
        var error = new IOException($"Invalid name: '{objectPath}'", unchecked((int)0x8007007B));
        string summary = FilePathProbe.SystemReason(error);
        Assert.DoesNotContain(objectPath, summary, StringComparison.Ordinal);
        Assert.InRange(summary.Length, 1, 200);
    }

    [Fact]
    public void Component_and_full_path_limits_use_their_own_units()
    {
        var limits = new FilePathLimits(MaxComponentUtf16: 6, MaxComponentUtf8: 8);
        Assert.Null(limits.Problem("abc", "😀😀"));
        Assert.NotNull(limits.Problem("abc", "😀😀x"));
        Assert.NotNull(limits.Problem("abc", "folder1/name"));
        var path = new FilePathLimits(MaxPathUtf8: 12);
        Assert.Null(path.Problem("abc", "😀😀"));
        Assert.NotNull(path.Problem("abcd", "😀😀"));
    }

    [Fact]
    public void Short_write_probe_leaves_unrelated_files_alone_and_removes_its_own_files()
    {
        using var root = new TempFolder();
        string existing = root.Combine(".custos-test-example");
        File.WriteAllText(existing, "previous");
        FilePathProbe.CheckWrite(root.Path, TestContext.Current.CancellationToken);
        Assert.Equal([existing], Directory.GetFiles(root.Path));
        Assert.Equal("previous", File.ReadAllText(existing));
    }

    [Fact]
    public void Immediate_Worm_never_creates_a_directory_for_the_access_test()
    {
        using var temp = new TempFolder();
        string absent = temp.Combine("missing");
        using var missing = new LocalStore(absent) { Worm = new WormSettings(7, 0) };
        Assert.Throws<DirectoryNotFoundException>(() => missing.GetPathLimits(probe: true, refresh: true, TestContext.Current.CancellationToken));
        Assert.Throws<DirectoryNotFoundException>(missing.Probe);
        Assert.False(Directory.Exists(absent));
        using var present = new LocalStore(temp.Path) { Worm = new WormSettings(7, 0) };
        var result = present.GetPathLimits(probe: true, refresh: true, TestContext.Current.CancellationToken);
        Assert.False(result.WriteTested);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
        Assert.Contains(Messages.PathProbeWormReadOnly, result.Details);
    }

    [Fact]
    public void Full_probe_of_a_filesystem_destination_cleans_its_trial_objects()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempFolder();
        string credential = Guid.NewGuid().ToString("N");
        using var store = new LocalStore(temp.Path, DestinationKinds.Unc) { CredentialId = credential };
        var result = store.GetPathLimits(probe: true, refresh: true, TestContext.Current.CancellationToken);
        Assert.True(result.WriteTested);
        Assert.NotNull(result.Limits.MaxComponentUtf16);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
        Assert.Equal(result, store.GetPathLimits(cancellationToken: TestContext.Current.CancellationToken));
        LocalStore.ForgetPathProfiles(credential);
        Assert.False(store.GetPathLimits(cancellationToken: TestContext.Current.CancellationToken).WriteTested);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void A_directory_beyond_MAX_PATH_reports_its_volume_and_creates_probe_folders_exclusively()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempFolder();
        string deep = temp.Combine(new string('a', 130), new string('b', 130));
        Directory.CreateDirectory(deep);
        var volume = WindowsFileVolume.Read(temp.Path);
        Assert.NotNull(volume.ComponentLimit);
        Assert.Equal(volume, WindowsFileVolume.Read(deep));

        string trial = Path.Combine(deep, "trial");
        WindowsFileVolume.CreateExclusiveDirectory(trial);
        string original = Path.Combine(trial, "existing.txt");
        File.WriteAllText(original, "keep");
        Assert.Throws<IOException>(() => WindowsFileVolume.CreateExclusiveDirectory(trial));
        Assert.Equal("keep", File.ReadAllText(original));
    }
}
