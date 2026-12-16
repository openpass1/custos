using System.Text;
using System.Text.Json;
using Custos.Core.Remote;

namespace Custos.Core.Tests;

public sealed class SnapshotSetupTests
{
    private const string Id = "1234567890abcdef1234567890abcdef";
    private const string Pin = "1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF1234567890ABCDEF";
    private static readonly string Key = SshKeys.PublicKeyLine(new byte[SshKeys.SeedLength], "custos-test");
    private const string Root = "/srv/Каталог с пробелами";

    [Fact]
    public void Installation_embeds_only_canonical_public_inputs_and_the_executor_owned_installer()
    {
        const string directory = Root + "/$(echo untrusted) ' #";
        string block = SnapshotSetup.InstallBlock(Id, Key + " ; echo user-comment", directory, Pin, "2.0.0", true);
        string first = block[..block.IndexOf('\n')];
        Assert.Equal("custos2-" + Id[..23], SnapshotSetup.LoginName(Id));
        Assert.Contains("/usr/bin/python3 -I -S - " + Id + " ", first);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(directory)), first);
        Assert.Contains(Pin.ToLowerInvariant() + " 2.0.0 offline 1024 1800 ", first);
        Assert.DoesNotContain("echo untrusted", block);
        Assert.DoesNotContain("user-comment", block);
        Assert.DoesNotContain('\r', block);
        Assert.EndsWith("\nCUSTOS_SNAPSHOT_INSTALL_EOF\n", block, StringComparison.Ordinal);
        Assert.Contains("https://github.com/openpass1/custos/releases/download/helper-v", block);
        Assert.Contains("pkeyutl", block);
        string online = SnapshotSetup.InstallBlock(Id, Key, "/" + new string('s', 4094), Pin, "2.0.12", false, 16, 10);
        Assert.Contains(" 2.0.12 github 16 10 ", online);
        Assert.True(Encoding.UTF8.GetByteCount(online) < 24 * 1024);
    }

    [Fact]
    public void Untrusted_text_cannot_supply_a_command_release_or_key_option()
    {
        foreach (string value in new[] { "", "00", new string('0', 32), Id.ToUpperInvariant(), Id + "\n" })
        {
            Assert.Throws<ArgumentException>(() => SnapshotSetup.LoginName(value));
        }
        foreach (string key in new[] { "", "restrict " + Key, "ssh-ed25519 " + new string('A', 68), Key + "\n" + Key })
        {
            Assert.Throws<ArgumentException>(() => SnapshotSetup.InstallBlock(Id, key, Root, Pin, "2.0.0", false));
        }
        foreach (string value in new[] { "https://example.test", "1.2.3", "2.03.1", "2.0", "2.0.1.0", "2.0.1\n" })
        {
            Assert.Throws<ArgumentException>(() => SnapshotSetup.InstallBlock(Id, Key, Root, Pin, value, false));
        }
        foreach (string path in new[] { "", "/", "//site", "rel", "/a/", "/a/..", "/a\nb", "/" + new string('ж', 2048) })
        {
            Assert.Throws<ArgumentException>(() => SnapshotSetup.InstallBlock(Id, Key, path, Pin, "2.0.0", false));
        }
        Assert.Throws<ArgumentException>(() => SnapshotSetup.InstallBlock(Id, Key, Root, Pin + " ", "2.0.0", false));
        Assert.Throws<EncoderFallbackException>(() => SnapshotSetup.InstallBlock(Id, Key, "/invalid\ud800", Pin, "2.0.0", false));
        Assert.Throws<ArgumentException>(() => SnapshotSetup.InstallBlock(Id, Key, Root, Pin, "2.0.0", false, 15));
        Assert.Throws<ArgumentException>(() => SnapshotSetup.InstallBlock(Id, Key, Root, Pin, "2.0.0", false, 16, 3601));
    }

    private static string Info(string mount = "/srv", string fs = "ext4", int timeout = 1200, long extents = 4) =>
        JsonSerializer.Serialize(new
        {
            Protocol = 2,
            GrantId = Id,
            Root,
            Mount = mount,
            FileSystem = fs,
            PolicySha256 = Pin,
            TimeoutSeconds = timeout,
            Extents = extents,
        });

    [Theory]
    [InlineData("xfs", 4, "lvm")]
    [InlineData("ext4", 2, "lvm")]
    [InlineData("zfs", 0, "zfs")]
    [InlineData("btrfs", 0, "btrfs")]
    public void Inspection_is_bound_to_the_preselected_root_and_permission(string fs, long extents, string method)
    {
        SnapshotSourceInfo info = SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(Info("/", fs, 60, extents)), Id, Root);
        Assert.Equal(method, info.Method);
        Assert.Equal(Root[1..], info.RelativeRoot);
        Assert.Equal(Pin, info.PolicySha256);
        Assert.Equal(60, info.TimeoutSeconds);
        Assert.Equal(extents, info.Extents);
        info = SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(Info()), Id, Root);
        Assert.Equal("Каталог с пробелами", info.RelativeRoot);
    }

    [Fact]
    public void Inspection_rejects_malformed_foreign_or_excessive_replies()
    {
        string json = Info();
        foreach (string reply in new[]
        {
            "", "{}", json + "{}",
            json.Replace(Id, new string('1', 32), StringComparison.Ordinal),
            json.Replace(Pin, Pin.ToLowerInvariant(), StringComparison.Ordinal),
            json[..^1] + ",\"Destination\":\"/backup\"}",
            json[..^1] + ",\"Protocol\":2}",
            Info("/sr"), Info(Root), Info("/srv/."), Info(fs: "nfs"), Info(fs: "btrfs"),
            Info(timeout: 0), Info(timeout: 3601), Info(extents: 0), Info(extents: -1),
            json + new string(' ', SnapshotSetup.InfoLimit),
        })
        {
            Assert.Throws<InvalidDataException>(() => SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(reply), Id, Root));
        }
        Assert.Throws<InvalidDataException>(() => SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(json), Id, "/srv/other"));
    }
}
