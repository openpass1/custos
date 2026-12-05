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
        var boundary = WindowsPathProbe.MeasureBoundary(255, (bytes, width) =>
        {
            string name = WindowsPathProbe.Name(bytes, width);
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
        var boundary = WindowsPathProbe.MeasureBoundary(255,
            (bytes, width) => WindowsPathProbe.Name(bytes, width).Length <= budget);
        Assert.Null(boundary.Utf8);
        Assert.Equal(budget, boundary.Utf16);
    }

    [Fact]
    public void A_server_counting_code_points_does_not_get_a_utf16_limit_from_BMP_samples()
    {
        var boundary = WindowsPathProbe.MeasureBoundary(255,
            (bytes, width) => WindowsPathProbe.Name(bytes, width).EnumerateRunes().Count() <= 143);
        Assert.Null(boundary.Utf16);
        Assert.Null(boundary.Utf8);
    }

    [Fact]
    public void An_accepted_sample_or_failed_unicode_control_is_not_a_measured_limit()
    {
        var all = WindowsPathProbe.MeasureBoundary(255, (_, _) => true);
        Assert.Equal(255, all.AsciiAccepted);
        Assert.Null(all.Utf16);
        Assert.Null(all.Utf8);
        var unclear = WindowsPathProbe.MeasureBoundary(255, (_, width) => width != 2);
        Assert.Null(unclear.Utf8);
        Assert.Null(unclear.Utf16);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4095, 0)]
    [InlineData(0, 1640)]
    public void The_deep_test_distinguishes_full_path_units_from_component_limits(int byteLimit, int unitLimit)
    {
        const int component = 255;
        static bool Descend(string _) => true;
        bool Fits(string parent, int n, int width)
        {
            string name = WindowsPathProbe.Name(n, width);
            string full = Path.Combine(parent, name);
            return Encoding.UTF8.GetByteCount(name) <= component
                && (byteLimit == 0 || Encoding.UTF8.GetByteCount(full) <= byteLimit)
                && (unitLimit == 0 || full.Length <= unitLimit);
        }
        var measured = WindowsPathProbe.MeasureDepth("общее", new(component, null, component), Fits, Descend);
        Assert.Equal(byteLimit == 0 ? null : (int?)byteLimit, measured.Bytes);
        Assert.Equal(unitLimit == 0 ? null : (int?)unitLimit, measured.Units);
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
        WindowsPathProbe.CheckWrite(root.Path, TestContext.Current.CancellationToken);
        Assert.Equal([existing], Directory.GetFiles(root.Path));
        Assert.Equal("previous", File.ReadAllText(existing));
    }

    [Fact]
    public void Immediate_Worm_never_creates_a_directory_for_the_access_test()
    {
        if (!OperatingSystem.IsWindows() || CustosEdition.IsLegacy)
        {
            return;
        }

        using var temp = new TempFolder();
        string absent = temp.Combine("missing");
        using var missing = new LocalStore(absent) { Worm = new WormSettings(7, 0) };
        Assert.Throws<DirectoryNotFoundException>(() => missing.GetPathLimits(probe: true, refresh: true, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(absent));
        using var present = new LocalStore(temp.Path) { Worm = new WormSettings(7, 0) };
        var result = present.GetPathLimits(probe: true, refresh: true, TestContext.Current.CancellationToken);
        Assert.False(result.WriteTested);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
        Assert.Contains(Messages.PathProbeWormReadOnly, result.Details);
    }

    [Fact]
    public void Full_probe_of_a_filesystem_destination_cleans_its_deep_tree()
    {
        if (!OperatingSystem.IsWindows() || CustosEdition.IsLegacy)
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
}
