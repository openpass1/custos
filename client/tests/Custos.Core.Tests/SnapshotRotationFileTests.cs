using Custos.Core.Backup;

namespace Custos.Core.Tests;

public sealed class SnapshotRotationFileTests
{
    [Fact]
    public void Unsupported_paths_and_platforms_never_offer_removal()
    {
        Assert.False(SnapshotRotationFile.Supported(@"\\example.invalid\share"));
        Assert.False(SnapshotRotationFile.Supported(@"\\?\C:\sets"));
        Assert.False(SnapshotRotationFile.Supported(@"C:\sets\..\other"));
        Assert.False(SnapshotRotationFile.Supported("relative"));
        using var temp = new TempFolder();
        string path = temp.WriteFile("one.zip", "original", DateTime.UnixEpoch);
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(SnapshotRotationFile.Supported(temp.Path));
            Assert.Throws<PlatformNotSupportedException>(() => SnapshotRotationFile.Open(temp.Path, path, forRemoval: true));
            Assert.Equal("original", File.ReadAllText(path));
        }
    }

    [Fact]
    public void Only_the_exact_opened_file_can_be_removed_once_and_never_through_a_review_handle()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows NTFS handles");
        using var temp = new TempFolder();
        string root = temp.Combine("sets");
        string path = temp.WriteFile("sets/old.zip", "old", DateTime.UnixEpoch);
        string kept = temp.WriteFile("sets/protected.zip", "kept", DateTime.UnixEpoch);
        Assert.True(SnapshotRotationFile.Supported(root));
        string identity;
        using (var review = SnapshotRotationFile.Open(root, path, forRemoval: false))
        {
            identity = review.Identity;
            Assert.Equal((int)'o', review.Stream.ReadByte());
            Assert.Throws<IOException>(review.Remove);
            Assert.Throws<IOException>(() => SnapshotRotationFile.Open(root, path, forRemoval: true));
            review.VerifyUnchanged();
        }

        using (var guard = SnapshotRotationFile.Open(root, kept, forRemoval: false))
        using (var removal = SnapshotRotationFile.Open(root, path, forRemoval: true))
        {
            Assert.Equal(identity, removal.Identity);
            static void Denied(Action operation) =>
                Assert.True(Record.Exception(operation) is IOException or UnauthorizedAccessException);
            Denied(() => File.WriteAllText(kept, "lost"));
            Denied(() => File.Move(path, path + ".moved"));
            Denied(() => File.WriteAllText(path, "new"));
            Denied(() => Directory.Move(root, root + ".moved"));
            guard.VerifyUnchanged();
            removal.Remove();
            Assert.Throws<IOException>(removal.Remove);
            Assert.False(File.Exists(path));
        }

        // Even a replacement with identical bytes and timestamps has a distinct file identity.
        temp.WriteFile("sets/old.zip", "old", DateTime.UnixEpoch);
        using var replacement = SnapshotRotationFile.Open(root, path, forRemoval: false);
        Assert.NotEqual(identity, replacement.Identity);
        Assert.Equal("kept", File.ReadAllText(kept));
    }

    [Fact]
    public void Read_only_multiple_links_extra_streams_and_siblings_are_never_removed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows NTFS handles");
        using var temp = new TempFolder();
        string root = temp.Combine("sets");
        string path = temp.WriteFile("sets/old.zip", "old", DateTime.UnixEpoch);
        string other = temp.WriteFile("other.zip", "sibling", DateTime.UnixEpoch);
        void Refuse(string file) => Assert.Throws<IOException>(() => SnapshotRotationFile.Open(root, file, forRemoval: true));

        Refuse(other);
        Refuse(Path.Combine(root, "..", "other.zip"));
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Refuse(path);
            using var guard = SnapshotRotationFile.Open(root, path, forRemoval: false);
            guard.VerifyUnchanged();
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        string alias = temp.Combine("alias.zip");
        File.CreateHardLink(alias, path);
        Refuse(path);
        File.Delete(alias);
        string stream = path + ":extra.zip";
        File.WriteAllText(stream, "extra");
        Refuse(path);
        Refuse(stream);
        Assert.Equal("extra", File.ReadAllText(stream));
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Equal("sibling", File.ReadAllText(other));
    }

    [Fact]
    public void Reparse_points_are_refused_along_the_whole_path()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows NTFS handles");
        using var temp = new TempFolder();
        string real = temp.Combine("real");
        string file = temp.WriteFile("real/sets/old.zip", "original", DateTime.UnixEpoch);
        string alias = temp.Combine("alias");
        try
        {
            Directory.CreateSymbolicLink(alias, real);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == 1314)
        {
            Assert.Skip("Creating links requires Windows developer mode or SeCreateSymbolicLinkPrivilege.");
        }
        string root = Path.Combine(alias, "sets");
        Assert.False(SnapshotRotationFile.Supported(root));
        Assert.Throws<IOException>(() => SnapshotRotationFile.Open(root, Path.Combine(root, "old.zip"), forRemoval: true));
        string link = temp.Combine("link.zip");
        File.CreateSymbolicLink(link, file);
        Assert.Throws<IOException>(() => SnapshotRotationFile.Open(temp.Path, link, forRemoval: true));
        Assert.Equal("original", File.ReadAllText(file));
    }
}
