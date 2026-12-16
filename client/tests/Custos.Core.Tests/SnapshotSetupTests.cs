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

    private static SnapshotScope Selection() => new([Root, "/srv/mail"], [Root + "/cache/*.tmp", "/srv/mail/tmp"],
        "postgresql", 5433, ["Бухгалтерия 1С", "files"]);

    private static string Extended(SnapshotScope scope, string[] ids, int protocol = 3) => JsonSerializer.Serialize(new
    {
        Protocol = protocol, GrantId = Id, Root, Mount = "/srv", FileSystem = "ext4", PolicySha256 = Pin,
        TimeoutSeconds = 1200, Extents = 4, Scope = scope, DatabaseIds = ids,
    });

    [Fact]
    public void The_install_block_carries_one_canonical_selection_token_without_shell_interpretation()
    {
        var scope = Selection() with { Roots = [Root, "/srv/mail", "/srv/$(echo nope) ' #"] };
        var block = SnapshotSetup.InstallBlock(Id, Key, Root, Pin, "2.0.0", false, scope: scope);
        string header = block[..block.IndexOf('\n')];
        Assert.Contains(" " + scope.Encode() + " ", header, StringComparison.Ordinal);
        Assert.DoesNotContain("echo nope", header, StringComparison.Ordinal);
        Assert.DoesNotContain(scope.Databases[0], header, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => SnapshotSetup.InstallBlock(Id, Key, "/different", Pin, "2.0.0", false, scope: scope));
    }

    [Fact]
    public void Extended_inspection_checks_each_root_and_retains_ordered_database_identities()
    {
        var scope = Selection();
        string[] ids = [new string('a', 64), new string('b', 64)];
        string json = Extended(scope, ids);
        var info = SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(json), Id, Root, scope);
        var copy = SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(json.PadRight(20000)), Id, Root, Selection());
        Assert.True(scope.SameAs(info.Scope));
        Assert.Equal(ids, info.DatabaseIds);
        Assert.Equal(info, copy);
        Assert.Equal(info.GetHashCode(), copy.GetHashCode());
        Assert.NotEqual(info, info with { DatabaseIds = [ids[1], ids[0]] });
        Assert.NotEqual(info, info with { Scope = scope with { Port = 5432 } });
        var filesOnly = scope with { Engine = "", Port = 0, Databases = [] };
        var files = SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(Extended(filesOnly, [])), Id, Root, filesOnly);
        Assert.Empty(files.DatabaseIds!);
        Assert.True(filesOnly.SameAs(files.Scope));
    }

    [Fact]
    public void Extended_inspection_refuses_downgrades_or_changes_to_the_selected_data()
    {
        var scope = Selection();
        string first = new('a', 64), second = new('b', 64);
        string[] ids = [first, second];
        string json = Extended(scope, ids);
        foreach (string reply in new[]
        {
            Info(), Extended(scope, ids, protocol: 2), Extended(scope, []), Extended(scope, [first]),
            Extended(scope, [first, first]), Extended(scope, [first, second.ToUpperInvariant()]),
            Extended(scope, [first, "abc"]), Extended(scope, [first, null!]), Extended(scope, null!),
            Extended(scope with { Roots = [Root, "/srv/other"] }, ids),
            Extended(scope with { Databases = ["files", "Бухгалтерия 1С"] }, ids),
            Extended(scope with { Engine = "mysql", Port = 3306 }, ids),
            Extended(scope with { Port = 5432 }, ids), Extended(scope with { Excludes = [] }, ids),
            json.Replace("\"Roots\":", "\"Destination\":\"/other\",\"Roots\":", StringComparison.Ordinal),
            json.Replace("\"Roots\":", "\"Roots\":[],\"Roots\":", StringComparison.Ordinal),
            json[..^1] + ",\"DatabaseIds\":[]}", json[..^1] + ",\"Destination\":\"/other\"}",
            json.PadRight(SnapshotSetup.InfoLimit + 1),
        })
        {
            Assert.Throws<InvalidDataException>(() => SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(reply), Id, Root, scope));
        }
        var wrongMount = scope with { Roots = [Root, "/srv/mail", "/srv2/other"] };
        Assert.Throws<InvalidDataException>(() =>
            SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(Extended(wrongMount, ids)), Id, Root, wrongMount));
        Assert.Throws<InvalidDataException>(() => SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(json), Id, Root));
        Assert.Throws<InvalidDataException>(() => SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(Info().PadRight(17000)), Id, Root));
        string nullExtension = Info()[..^1] + ",\"Scope\":null,\"DatabaseIds\":null}";
        Assert.Throws<InvalidDataException>(() => SnapshotSetup.ParseInfo(Encoding.UTF8.GetBytes(nullExtension), Id, Root));
    }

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
