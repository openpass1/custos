using System.Text;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection("Application planner")]
public sealed class AppFilesTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Reads_UTF8_and_lists_files_and_directories_at_one_level_in_ordinal_order()
    {
        string root = TestPlace.NewFolder("app");
        string sub = Directory.CreateDirectory(root + "/sub").FullName;
        File.WriteAllText(sub + "/nested.conf", "not a direct child");
        string first = root + "/B.conf";
        string second = root + "/a.conf";
        File.WriteAllText(second, "данные", Encoding.UTF8);
        File.WriteAllText(first, "ok");
        var files = new AppFiles(root + "/", Token);
        Assert.Equal([first, second], files.Glob(root + "/*.conf"));
        Assert.Equal([first], files.Glob(root + "/[A-Z].conf"));
        Assert.Equal([first, second, sub], files.Glob(root + "/*"));
        Assert.Equal("данные", files.Read(second));
        Assert.Equal("ok", files.Read(first));
        Assert.Null(files.Read(root + "/missing"));
        Assert.Empty(files.Glob(root + "/missing/*.conf"));
        Assert.Null(files.Read(second + "/wp-config.php"));
        Assert.False(files.Incomplete);
    }

    [Fact]
    public void A_config_must_stay_inside_the_exact_root()
    {
        string root = TestPlace.NewFolder("app");
        string sibling = Directory.CreateDirectory(root + "-sibling").FullName;
        File.WriteAllText(sibling + "/secret", "private");
        var files = new AppFiles(root, Token);
        Assert.Null(files.Read(sibling + "/secret"));
        Assert.True(files.Incomplete);
        Assert.Null(files.Read(root + "/../" + Path.GetFileName(sibling) + "/secret"));
        Assert.Null(files.Read("relative"));
        Assert.Empty(files.Glob(sibling + "/*"));
        Assert.Empty(files.Glob(root + "/*/*.conf"));
        Assert.Empty(files.Glob(root + "/[0-9]/*.conf"));
    }

    [Fact]
    public void A_link_inside_or_above_the_root_is_not_a_config_and_a_FIFO_is_never_opened_for_reading()
    {
        string root = TestPlace.NewFolder("app");
        string outside = TestPlace.NewFolder("outside");
        File.WriteAllText(outside + "/file", "private");
        File.CreateSymbolicLink(root + "/link", outside + "/file");
        Directory.CreateSymbolicLink(root + "/site", outside);
        string fifo = root + "/pipe";
        var made = Tool.Run("mkfifo", [fifo]);
        Assert.True(made.ExitCode == 0, made.Output);
        var files = new AppFiles(root, Token);
        Assert.Null(files.Read(fifo));
        Assert.True(files.Incomplete);
        Assert.Null(files.Read(root + "/link"));
        Assert.Null(files.Read(root + "/site/file"));
        Assert.Empty(files.Glob(root + "/site/*"));
        Assert.Empty(files.Glob(root + "/*"));
        var viaLink = new AppFiles(root + "/site", Token);
        Assert.Null(viaLink.Read(root + "/site/file"));
        Assert.True(viaLink.Incomplete);
    }

    [Fact]
    public void A_site_replaced_after_listing_cannot_redirect_a_read()
    {
        string root = TestPlace.NewFolder("app");
        string site = Directory.CreateDirectory(root + "/example").FullName;
        string outside = TestPlace.NewFolder("outside");
        File.WriteAllText(outside + "/wp-config.php", "private");
        var files = new AppFiles(root, Token);
        Assert.Equal(site, Assert.Single(files.Glob(root + "/*")));
        Directory.Move(site, site + ".old");
        Directory.CreateSymbolicLink(site, outside);
        Assert.Null(files.Read(site + "/wp-config.php"));
        Assert.True(files.Incomplete);
    }

    [Fact]
    public void Rejects_kernel_mounts_even_for_regular_looking_files()
    {
        var files = new AppFiles("/proc", Token);
        Assert.Null(files.Read("/proc/version"));
        Assert.True(files.Incomplete);
        Assert.Empty(files.Glob("/proc/*"));
    }

    [Fact]
    public void Malformed_UTF8_and_oversized_files_are_not_partial_configurations()
    {
        string root = TestPlace.NewFolder("app");
        string path = root + "/config";
        File.WriteAllBytes(path, [0x61, 0xc3]);
        var malformed = new AppFiles(root, Token);
        Assert.Null(malformed.Read(path));
        Assert.True(malformed.Incomplete);
        File.WriteAllText(path, new string('a', (256 * 1024) + 1));
        var oversized = new AppFiles(root, Token);
        Assert.Null(oversized.Read(path));
        Assert.True(oversized.Incomplete);
    }

    [Fact]
    public void The_byte_limit_is_shared_by_the_whole_search()
    {
        string root = TestPlace.NewFolder("app");
        string path = root + "/config";
        string text = new('я', 128 * 1024);
        File.WriteAllText(path, text);
        var files = new AppFiles(root, Token);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(text, files.Read(path));
        }
        Assert.False(files.Incomplete);
        Assert.Null(files.Read(path));
        Assert.True(files.Incomplete);
    }

    [Fact]
    public void A_large_directory_is_bounded_and_reports_truncation()
    {
        string root = TestPlace.NewFolder("app");
        for (int i = 0; i < 129; i++)
        {
            File.WriteAllText(Path.Combine(root, FormattableString.Invariant($"{i}.conf")), string.Empty);
        }
        var files = new AppFiles(root, Token);
        var paths = files.Glob(root + "/*.conf");
        Assert.Equal(128, paths.Length);
        Assert.Equal(Directory.GetFiles(root).Order(StringComparer.Ordinal).Take(128), paths);
        Assert.True(files.Incomplete);
    }

    [Fact]
    public void Cancellation_is_not_a_missing_config()
    {
        string root = TestPlace.NewFolder("app");
        using var stop = new CancellationTokenSource();
        var files = new AppFiles(root, stop.Token);
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => files.Read(root + "/file"));
        Assert.Throws<OperationCanceledException>(() => files.Glob(root + "/*"));
    }
}
