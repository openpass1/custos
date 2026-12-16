extern alias SshHelper;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Remote;
using Entry = SshHelper::Custos.Helper.Program;
using Export = SshHelper::Custos.Helper.SnapshotExport;
using HelperMount = SshHelper::Custos.Service.Platform.MountEntry;
using HelperScope = SshHelper::Custos.Core.Remote.SnapshotScope;
using HelperStatus = SshHelper::Custos.Core.Remote.SnapshotStatus;
using HelperTable = SshHelper::Custos.Service.Platform.MountTable;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Snapshots = SshHelper::Custos.Service.Platform.StrictLvmSnapshot;

namespace Custos.Linux.Tests;

[Collection(HelperLabGroup.Name)]
public sealed class HelperScopeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static Policy Example() => new("/srv", "/srv/site", "ext4", "test-origin", 16, 60);

    [Fact]
    public void The_original_six_fields_stay_byte_identical_and_extended_grants_bind_all_database_ids()
    {
        var old = Example();
        const string expected = """{"Mount":"/srv","Root":"/srv/site","FileSystem":"ext4","OriginUuid":"test-origin","Extents":16,"TimeoutSeconds":60}""";
        Assert.Equal(expected, JsonSerializer.Serialize(old));
        Assert.Equal(old, Policy.Parse(Encoding.UTF8.GetBytes(expected)));
        var scope = new HelperScope([old.Root, "/srv/data"], ["/srv/data/tmp/*"], "postgresql", 5432, ["Склад", "Sales DB"]);
        string id = new('a', 64);
        var policy = old with { Scope = scope, DatabaseIds = [id, new string('b', 64)] };
        var read = Policy.Parse(JsonSerializer.SerializeToUtf8Bytes(policy));
        Assert.True(scope.SameAs(read.Scope));
        Assert.Equal(policy.DatabaseIds, read.DatabaseIds);
        Assert.Equal(["site", "data"], read.RelativeRoots);
        Assert.Equal(["data/tmp/*"], read.RelativeExcludes);
        foreach (var bad in new[]
        {
            old with { DatabaseIds = [] }, policy with { DatabaseIds = null }, policy with { DatabaseIds = [id] },
            policy with { DatabaseIds = [id, id] }, policy with { DatabaseIds = [id, new string('A', 64)] },
            policy with { DatabaseIds = [id, null!] }, policy with { Root = "/srv/other" },
            policy with { Scope = scope with { Roots = [old.Root, "/srv2/data"] } },
            policy with { Scope = scope with { Roots = [old.Root, old.Root + "/inner"] } },
            policy with { Scope = scope with { Excludes = ["/srv/data/../private"] } },
        })
        {
            Assert.Throws<InvalidDataException>(() => Policy.Parse(JsonSerializer.SerializeToUtf8Bytes(bad)));
        }
        string altered = JsonSerializer.Serialize(policy).Replace("\"Roots\":", "\"Destination\":\"/other\",\"Roots\":", StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => Policy.Parse(Encoding.UTF8.GetBytes(altered)));
    }

    [Fact]
    public void Only_a_valid_extended_policy_may_exceed_the_previous_json_limit()
    {
        var policy = Example();
        string[] masks = [.. Enumerable.Range(100, 34).Select(i => policy.Root + "/" + i + new string('я', 100))];
        var scope = new HelperScope([policy.Root], masks, "", 0, []);
        Assert.True(scope.SameAs(HelperScope.Decode(scope.Encode())));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(policy with { Scope = scope, DatabaseIds = [] });
        Assert.InRange(bytes.Length, 16385, 65536);
        Assert.True(scope.SameAs(Policy.Parse(bytes).Scope));
        Assert.Throws<InvalidDataException>(() => Policy.Parse(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(policy).PadRight(16385))));
        Assert.Throws<InvalidDataException>(() => Policy.Parse(new byte[65537]));
    }

    [Fact]
    public void A_second_mount_or_an_excluded_nested_mount_is_never_silently_skipped()
    {
        var mount = new HelperMount(253, 0, "/", "/srv", "ext4", "/dev/test") { MountId = 32 };
        var scope = new HelperScope(["/srv/site", "/srv/data"], ["/srv/data/tmp"], "", 0, []);
        var policy = Example() with { Scope = scope, DatabaseIds = [] };
        Assert.Equal(mount, policy.CheckMount(new HelperTable([mount])));
        foreach (string path in new[] { "/srv/data", "/srv/data/tmp", "/srv/data/tmp/inner" })
        {
            var other = mount with { MountId = 33, MountPoint = path };
            var error = Assert.Throws<IOException>(() => policy.CheckMount(new HelperTable([mount, other])));
            Assert.Equal(HelperStatus.MixedVolumes, Entry.StatusOf(error, HelperStatus.Unsupported, HelperStatus.Success));
        }
        var zfs = policy with { FileSystem = "zfs", OriginUuid = "1", Extents = 0,
            Scope = new HelperScope(["/srv/site", "/srv/.zfs/snapshot"], [], "", 0, []) };
        Assert.Throws<IOException>(() => zfs.CheckMount(new HelperTable([mount with { FileSystem = "zfs" }])));
    }

    [Fact]
    public async Task A_missing_or_linked_second_directory_refuses_the_whole_archive_before_the_header()
    {
        string view = TestPlace.NewFolder("helper-scope-link");
        Directory.CreateDirectory(Path.Combine(view, "site"));
        var policy = Example() with { Scope = new HelperScope(["/srv/site", "/srv/extra"], [], "", 0, []), DatabaseIds = [] };
        using var wire = new MemoryStream();
        async Task RefusedAsync()
        {
            var error = await Assert.ThrowsAsync<IOException>(() =>
                Export.SendArchiveAsync(view, policy, new byte[32], (bytes, _) => wire.Write(bytes), Token));
            Assert.Equal(HelperStatus.SourceChanged, Entry.StatusOf(error, HelperStatus.ArchiveFailed, HelperStatus.Success));
            Assert.Equal(0, wire.Length);
        }
        await RefusedAsync();
        Directory.CreateSymbolicLink(Path.Combine(view, "extra"), TestPlace.NewFolder("unapproved"));
        await RefusedAsync();
    }

    [Fact]
    public async Task Real_tar_in_one_view_applies_anchored_component_masks_and_keeps_all_literal_roots()
    {
        string view = TestPlace.NewFolder("helper-scope-files");
        string[] keep = ["-сайт/report", "-сайт/sub/cache/visible", "-сайт/a/b/keep.log", "data/Проект 2/x.tmp"];
        string[] drop = ["-сайт/cache/hidden", "-сайт/a/hide.log", "-сайт/1.tmp", "data/Проект 2/skip.csv", "private"];
        foreach (string name in keep.Concat(drop))
        {
            string path = Path.Combine(view, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
        }
        var scope = new HelperScope(["/srv/-сайт", "/srv/data/Проект 2"],
            ["/srv/-сайт/cache", "/srv/-сайт/*/*.log", "/srv/-сайт/?.tmp", "/srv/data/Проект 2/*.csv"], "", 0, []);
        var policy = Example() with { Root = scope.Roots[0], Scope = scope, DatabaseIds = [] };
        var files = await TarAsync(view, policy);
        Assert.Equal(keep.Length, files.Count);
        foreach (string name in keep)
        {
            Assert.Equal(name, files[name]);
        }
    }

    [Fact]
    public async Task SQLite_main_WAL_SHM_and_rollback_journal_are_omitted_from_the_file_archive()
    {
        string view = TestPlace.NewFolder("helper-sqlite-archive");
        string folder = Directory.CreateDirectory(Path.Combine(view, "site", "data")).FullName;
        foreach (string suffix in new[] { "", "-wal", "-shm", "-journal", ".txt" })
        {
            File.WriteAllText(Path.Combine(folder, "файл.db" + suffix), suffix);
        }
        File.WriteAllText(Path.Combine(folder, "other.log"), "excluded");
        var scope = new HelperScope(["/srv/site"], ["/srv/site/data/*.log"], "sqlite", 0, ["/srv/site/data/файл.db"]);
        var policy = Example() with { Scope = scope, DatabaseIds = [new string('a', 64)] };
        var result = Assert.Single(await TarAsync(view, policy));
        Assert.Equal("site/data/файл.db.txt", result.Key);
        Assert.Equal(".txt", result.Value);
    }

    [Theory]
    [InlineData("/", "/var")]
    [InlineData("/", "/var/tmp")]
    [InlineData("/var", "/var/tmp")]
    public async Task An_older_key_cannot_back_up_another_keys_private_SQLite_work_directory(string mount, string root)
    {
        string view = TestPlace.NewFolder("helper-sqlite-private");
        string relative = Path.GetRelativePath(mount, HelperScope.SqliteWork);
        string work = Directory.CreateDirectory(Path.Combine(view, relative)).FullName;
        File.WriteAllText(Path.Combine(work, "copy"), "private");
        File.WriteAllText(work + ".txt", "neighbour");
        var policy = Example() with { Mount = mount, Root = root };
        var result = Assert.Single(await TarAsync(view, policy));
        Assert.Equal(relative + ".txt", result.Key);
        Assert.Equal("neighbour", result.Value);
        foreach (string reserved in new[] { HelperScope.SqliteWork, HelperScope.SqliteWork + "/inside" })
        {
            Assert.Throws<InvalidDataException>(() => (policy with { Root = reserved }).Validate());
        }
    }

    [Fact]
    public void A_second_mount_of_the_same_volume_must_not_alias_the_private_work_tree()
    {
        var system = new HelperMount(253, 0, "/", "/", "ext4", "/dev/test") { MountId = 32 };
        var alias = system with { MountPoint = "/alias", MountId = 33 };
        var table = new HelperTable([system, alias]);
        var policy = Example() with { Mount = "/alias", Root = "/alias/var" };
        Assert.Throws<IOException>(() => policy.CheckMount(table));
        Assert.Equal(alias, (policy with { Root = "/alias/var/log" }).CheckMount(table));
    }

    private static async Task<Dictionary<string, string>> TarAsync(string view, Policy policy)
    {
        byte[] pin = HelperNativeSnapshotTests.Pin(policy);
        using var wire = new MemoryStream();
        byte[] receipt = await Export.SendArchiveAsync(view, policy, pin, (bytes, _) => wire.Write(bytes), Token);
        wire.Write(receipt);
        return Receive(wire.ToArray(), policy, pin);
    }

    internal static void RefuseMixed(string first, string second)
    {
        var scope = new SnapshotScope([first, second], [], "", 0, []);
        var error = Assert.Throws<IOException>(() => Snapshots.PreparePolicy(scope.Encode(), "64", "60", Token));
        Assert.Equal(HelperStatus.MixedVolumes, Entry.StatusOf(error, HelperStatus.Unsupported, HelperStatus.Success));
    }

    // Called by each disposable volume lab. Check the actual installer, info and receiver as well
    // as the snapshot. Live writes start at the header, before GNU tar opens either directory.
    internal static async Task RoundTripAsync(Policy origin)
    {
        string first = Directory.CreateDirectory(Path.Combine(origin.Mount, "multi-site")).FullName;
        string second = Directory.CreateDirectory(Path.Combine(origin.Mount, "multi-data")).FullName;
        RefuseMixed(first, TestPlace.NewFolder("elsewhere"));
        var scope = new SnapshotScope([first, second], [second + "/*.scratch"], "", 0, []);
        foreach (string root in scope.Roots)
        {
            File.WriteAllText(Path.Combine(root, "marker"), "before");
        }
        File.WriteAllText(Path.Combine(second, "skip.scratch"), "excluded");
        byte[] config = Snapshots.PreparePolicy(scope.Encode(), "64", "60", Token);
        var policy = Policy.Parse(config);
        Assert.Equal(origin.OriginUuid, policy.OriginUuid);
        string id = Guid.NewGuid().ToString("N");
        byte[] hash = SHA256.HashData(config);
        byte[] info = Snapshots.DescribePolicy(id, policy, hash, Token);
        var source = SnapshotSetup.ParseInfo(info, id, first, scope);
        Assert.True(scope.SameAs(source.Scope));
        Assert.Empty(source.DatabaseIds!);
        Assert.Equal(Convert.ToHexString(hash), source.PolicySha256);
        Assert.Throws<InvalidDataException>(() => SnapshotSetup.ParseInfo(info, id, first));
        using var wire = new MemoryStream();
        byte[] pin = SnapshotWire.BoundHash(id, hash);
        await Export.ExportAsync(policy, pin, (bytes, _) =>
        {
            if (wire.Length == 0)
            {
                foreach (string root in scope.Roots)
                {
                    File.WriteAllText(Path.Combine(root, "marker"), "after");
                }
            }
            wire.Write(bytes);
        }, Token);
        var files = Receive(wire.ToArray(), policy, pin);
        Assert.Equal(2, files.Count);
        foreach (string root in policy.RelativeRoots)
        {
            Assert.Equal("before", files[root + "/marker"]);
            Assert.Equal("after", File.ReadAllText(Path.Combine(origin.Mount, root, "marker")));
        }
    }

    private static Dictionary<string, string> Receive(byte[] data, Policy policy, byte[] pin)
    {
        using var ssh = new HelperSnapshotTests.Session(data, 0);
        using var remote = new HelperClient(ssh).Start(SnapshotWire.Command, Token);
        using var reader = new SnapshotReceiver.Reader(remote, policy.RelativeRoots, policy.RelativeExcludes, pin, 1048576,
            null, Token, policy.Scope?.RelativeSqliteFiles(policy.Mount), policy.Mount);
        using var staging = new MemoryStream();
        byte[] buffer = new byte[4096];
        int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            staging.Write(buffer.AsSpan(0, read));
        }
        staging.Position = 0;
        return HelperSnapshotTests.Contents(staging);
    }
}
