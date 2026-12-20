using System.Security.Cryptography;
using System.Text;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class ProfileFileTests
{
    [Fact]
    public void The_selected_package_keeps_its_exact_bytes_even_if_the_path_is_replaced()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] source = Encoding.UTF8.GetBytes(ProfileReaderTests.Example());
        byte[] signed = SignedProfileTests.Sign(key, source);
        byte[] package = new byte[SignedProfile.MaxBytes];
        signed.CopyTo(package, 0);
        package.AsSpan(signed.Length).Fill((byte)' ');

        string path = Path.Combine(TestPlace.NewFolder("profile"), "профиль.json");
        File.WriteAllBytes(path, package);
        using var selected = Native.OpenProfile(path);
        File.Move(path, path + ".old");
        File.WriteAllBytes(path, new byte[SignedProfile.MaxBytes + 1]);

        byte[] bytes = ProfileFile.Read(selected, SignedProfile.MaxBytes);
        Assert.Equal(package, bytes);
        Assert.Equal(source, SignedProfile.Verify(bytes).Source);
        using var replaced = Native.OpenProfile(path);
        var error = Assert.Throws<ProfileException>(() => ProfileFile.Read(replaced, SignedProfile.MaxBytes));
        Assert.Equal("package_too_large", error.Code);
    }

    [Fact]
    public void A_profile_requires_a_regular_file_and_rejects_final_links()
    {
        string directory = TestPlace.NewFolder("profile");
        string path = Path.Combine(directory, "private.json");
        File.WriteAllText(path, "private");
        string link = path + ".link";
        File.CreateSymbolicLink(link, path);

        foreach (string invalid in new[] { directory, link, path + ".missing", path + "\0suffix", "/dev/null" })
        {
            var error = Assert.Throws<IOException>(() => Native.OpenProfile(invalid));
            Assert.DoesNotContain(directory, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_fifo_is_rejected_without_waiting_for_a_writer()
    {
        string fifo = Path.Combine(TestPlace.NewFolder("profile"), "fifo");
        Assert.Equal(0, Tool.Run("mkfifo", [fifo]).ExitCode);
        var token = TestContext.Current.CancellationToken;
        await Task.Run(() => Assert.Throws<IOException>(() => Native.OpenProfile(fifo)), token)
            .WaitAsync(TimeSpan.FromSeconds(10), token);
    }
}
