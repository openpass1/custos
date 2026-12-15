using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class CarbonioMailLinksTests
{
    [Fact]
    public void Absolute_and_relative_links_resolve_inside_the_snapshot()
    {
        string snapshot = Tree();
        File.WriteAllText(Path.Combine(snapshot, "mail", "message"), "message");
        Directory.CreateSymbolicLink(Path.Combine(snapshot, "mail", "folder"), "/shared");
        File.CreateSymbolicLink(Path.Combine(snapshot, "shared", "attachment"), "../mail/./message");
        File.CreateSymbolicLink(Path.Combine(snapshot, "mail", "via-folder"), "/mail/folder/attachment");

        Check(snapshot);
    }

    [Fact]
    public void A_directory_link_checks_entries_in_the_linked_directory_too()
    {
        string snapshot = Tree();
        Directory.CreateSymbolicLink(Path.Combine(snapshot, "mail", "folder"), "/shared");
        File.WriteAllText(Path.Combine(snapshot, "other", "data"), "outside the archive");
        File.CreateSymbolicLink(Path.Combine(snapshot, "shared", "blob"), "/other/data");

        Assert.Throws<IOException>(() => Check(snapshot));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/mail")]
    [InlineData("/mail/link")]
    [InlineData("/mail/missing")]
    [InlineData("/other/../mail/message")]
    [InlineData("/other/bridge")]
    public void Unrecoverable_mail_links_fail_before_archiving(string target)
    {
        string snapshot = Tree();
        File.WriteAllText(Path.Combine(snapshot, "mail", "message"), "message");
        File.CreateSymbolicLink(Path.Combine(snapshot, "other", "bridge"), "/mail/message");
        File.CreateSymbolicLink(Path.Combine(snapshot, "mail", "link"), target);

        Assert.Throws<IOException>(() => Check(snapshot));
    }

    [Fact]
    public void Cancellation_stops_the_mail_volume_walk()
    {
        string snapshot = Tree();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => CarbonioMailLinks.Validate(snapshot, ["/mail"], ["/mail"], cancel.Token));
    }

    private static void Check(string root) =>
        CarbonioMailLinks.Validate(root, ["/mail"], ["/mail", "/shared"], CancellationToken.None);

    private static string Tree()
    {
        string root = TestPlace.NewFolder("carbonio-mail-links");
        foreach (string folder in new[] { "mail", "shared", "other" })
        {
            Directory.CreateDirectory(Path.Combine(root, folder));
        }

        return root;
    }
}
