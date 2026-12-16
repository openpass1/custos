extern alias SshHelper;

using System.Buffers.Binary;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Remote;
using Custos.Service.Platform;
using Export = SshHelper::Custos.Helper.SnapshotExport;
using Policy = SshHelper::Custos.Helper.SourcePolicy;
using Entry = SshHelper::Custos.Helper.Program;
using HelperMount = SshHelper::Custos.Service.Platform.MountEntry;
using HelperTable = SshHelper::Custos.Service.Platform.MountTable;

namespace Custos.Linux.Tests;

[Collection(HelperLabGroup.Name)]
public sealed class HelperSnapshotTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly byte[] Pin = SHA256.HashData("local policy"u8);

    private static Policy Example(string mount = "/srv", string folder = "site") =>
        new(mount, Path.Combine(mount, folder), "ext4", "test-origin", 16, 60);

    [Fact]
    public void The_source_assembly_has_no_agent_or_destination_dependency()
    {
        Assert.All(typeof(Entry).Assembly.GetReferencedAssemblies(), reference =>
            Assert.True(reference.Name == "Microsoft.Win32.Primitives"
                || reference.Name!.StartsWith("System.", StringComparison.Ordinal), reference.Name));
        string id = Guid.NewGuid().ToString("N");
        Assert.True(Entry.Allowed([id], SnapshotWire.Command));
        Assert.True(Entry.Allowed([id], SnapshotSetup.InfoCommand));
        Assert.False(Entry.Allowed([id], SnapshotSetup.InfoCommand + " " + id));
        Assert.False(Entry.Allowed([id], "--prepare-policy"));
        Assert.False(Entry.Allowed([id], "snapshot-v2 /srv"));
        Assert.False(Entry.Allowed([id], "agent"));
        Assert.False(Entry.Allowed([id], "tar-since 0 gzip"));
        Assert.False(Entry.Allowed([id, "other"], SnapshotWire.Command));
        Assert.False(Entry.Allowed(["../site"], SnapshotWire.Command));
        Assert.False(Entry.Allowed([id + " "], SnapshotWire.Command));
    }

    [Fact]
    public void Local_policy_rejects_unknown_fields_duplicates_and_ambiguous_paths()
    {
        var policy = Example();
        string json = JsonSerializer.Serialize(policy);
        Assert.Equal(policy, Policy.Parse(Encoding.UTF8.GetBytes(json)));
        foreach (string field in new[] { "Destination", "Root", "Command" })
        {
            string duplicate = json[..^1] + ",\"" + field + "\":\"/srv/sub\"}";
            Assert.Throws<JsonException>(() => Policy.Parse(Encoding.UTF8.GetBytes(duplicate)));
        }
        foreach (var bad in new[]
        {
            policy with { Root = "/srv/site/../other" }, policy with { Root = "/srv2/site" },
            policy with { Mount = "/srv/" }, policy with { Mount = "/srv/site" },
            policy with { FileSystem = "overlay" }, policy with { TimeoutSeconds = 0 }, policy with { Extents = 0 },
        })
        {
            Assert.Throws<InvalidDataException>(() => Policy.Parse(JsonSerializer.SerializeToUtf8Bytes(bad)));
        }
    }

    [Fact]
    public void No_live_fallback_for_a_lost_duplicated_nested_or_redirected_mount()
    {
        var policy = Example();
        var mount = new HelperMount(253, 0, "/", "/srv", "ext4", "/dev/test") { MountId = 32 };
        Assert.Equal(mount, policy.CheckMount(new HelperTable([mount])));
        Assert.Throws<IOException>(() => policy.CheckMount(new HelperTable([])));
        Assert.Throws<IOException>(() => policy.CheckMount(new HelperTable([mount, mount])));
        Assert.Throws<IOException>(() => policy.CheckMount(new HelperTable([mount with { Root = "/other" }])));
        Assert.Throws<IOException>(() => policy.CheckMount(new HelperTable([mount, mount with { MountPoint = "/srv/site/data" }])));
        Assert.Throws<IOException>(() => policy.CheckMount(new HelperTable([mount with { MountPoint = "/" }])));
        Assert.Equal(mount, policy.CheckMount(new HelperTable([mount, mount with { MountPoint = "/srv/site2/data" }])));
    }

    [Fact]
    public async Task A_link_in_the_approved_root_is_refused_before_sending_a_byte()
    {
        string view = TestPlace.NewFolder("helper-link");
        Directory.CreateSymbolicLink(Path.Combine(view, "site"), TestPlace.NewFolder("sibling"));
        using var wire = new MemoryStream();
        await Assert.ThrowsAsync<IOException>(() => Export.SendArchiveAsync(view, Example(), Pin, (bytes, _) => wire.Write(bytes), Token));
        Assert.Equal(0, wire.Length);
    }

    [Fact]
    public async Task A_complete_tar_alone_is_not_success()
    {
        string view = TestPlace.NewFolder("helper-view");
        string root = Path.Combine(view, "site");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "документ 1"), "checked");
        File.WriteAllText(Path.Combine(view, "outside"), "excluded");
        File.CreateSymbolicLink(Path.Combine(root, "link"), "../outside");
        using var wire = new MemoryStream();
        byte[] receipt = await Export.SendArchiveAsync(view, Example(), Pin, (bytes, _) => wire.Write(bytes), Token);

        // These are the exact bytes available before LVM final validation and cleanup.
        Assert.Throws<EndOfStreamException>(() => Receive(wire.ToArray(), "site", Pin));
        wire.Write(receipt);
        byte[] valid = wire.ToArray();
        using var result = Receive(valid, "site", Pin);
        var files = Contents(result);
        Assert.Equal("checked", files["site/документ 1"]);
        Assert.Equal("->../outside", files["site/link"]);
        Assert.Equal(2, files.Count);

        Assert.Throws<InvalidDataException>(() => Receive(valid, "sibling", Pin));
        Assert.Throws<InvalidDataException>(() => Receive(valid, "site", new byte[32]));
        Assert.Throws<InvalidDataException>(() => Receive(valid, "site", Pin, exit: 1));
        Assert.Throws<InvalidDataException>(() => Receive(valid, "site", Pin, limit: 512));
        Assert.Throws<InvalidDataException>(() => Receive([.. valid, 0], "site", Pin));
        Assert.Throws<EndOfStreamException>(() => Receive(valid[..^1], "site", Pin));
        valid[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => Receive(valid, "site", Pin));
    }

    [Theory]
    [InlineData("site/link/child")]
    [InlineData("site/link")]
    [InlineData("site/../sibling")]
    [InlineData("site/missing/child")]
    [InlineData("sibling")]
    public void Correct_checksum_does_not_authorize_an_inconsistent_inventory(string unexpected)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "site"));
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "site/link") { LinkName = "sibling" });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, unexpected));
        }
        byte[] data = tar.ToArray();
        byte[] frame = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(frame, data.Length);
        byte[] finish = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(finish.AsSpan(4), data.Length);
        byte[] wire = [.. SnapshotWire.Magic, .. Pin, .. frame, .. data, .. finish, .. SHA256.HashData(data)];
        Assert.Throws<InvalidDataException>(() => Receive(wire, "site", Pin));
    }

    [Theory]
    [InlineData("xfs")]
    [InlineData("ext4")]
    public async Task The_export_contains_the_original_file_even_if_live_data_changes_before_tar_starts(string fs)
    {
        Disks.Require(Disks.CanLvm && Disks.Have("mkfs." + fs), $"Needs LVM and {fs}.");
        using var disk = new Disks.LvmVolume(768, 384, fs);
        var origin = Assert.IsType<LogicalVolume>(Lvm.Get(disk.Group, "data"));
        var policy = Example(disk.MountPoint, "проект сайта") with { FileSystem = fs, OriginUuid = StrictLvmSnapshot.OriginUuid(origin) };
        Directory.CreateDirectory(policy.Root);
        string file = Path.Combine(policy.Root, "record");
        File.WriteAllText(file, "before");
        File.WriteAllText(Path.Combine(disk.MountPoint, "private"), "not part of this key");
        using var wire = new MemoryStream();
        await Export.ExportAsync(policy, Pin, (bytes, _) =>
        {
            if (wire.Length == 0)
            {
                File.WriteAllText(file, "after");
                File.WriteAllText(Path.Combine(policy.Root, "late"), "new file");
            }
            if (bytes.Length == 44 && bytes[..4].SequenceEqual(new byte[4]))
            {
                Assert.Equal(["data"], disk.Volumes());
            }
            wire.Write(bytes);
        }, Token);

        using var archive = Receive(wire.ToArray(), policy.RelativeRoot, Pin);
        var files = Contents(archive);
        Assert.Single(files);
        Assert.Equal("before", files[policy.RelativeRoot + "/record"]);
        Assert.Equal("after", File.ReadAllText(file));
        Assert.Equal(["data"], disk.Volumes());
        await HelperScopeTests.RoundTripAsync(policy);
        Assert.Equal(["data"], disk.Volumes());
    }

    [Fact]
    public async Task A_failed_receiver_does_not_hold_the_LV_or_get_a_receipt()
    {
        Disks.Require(Disks.CanLvm, "Needs LVM.");
        using var disk = new Disks.LvmVolume(320, 128);
        var origin = Assert.IsType<LogicalVolume>(Lvm.Get(disk.Group, "data"));
        var policy = Example(disk.MountPoint) with { OriginUuid = StrictLvmSnapshot.OriginUuid(origin) };
        Directory.CreateDirectory(policy.Root);
        File.WriteAllText(Path.Combine(policy.Root, "data"), "value");
        int writes = 0;
        await Assert.ThrowsAsync<IOException>(() => Export.ExportAsync(policy, Pin, (_, _) =>
        {
            if (++writes == 3)
            {
                throw new IOException("stopped reading");
            }
        }, Token));
        Assert.Equal(3, writes);
        Assert.Equal(["data"], disk.Volumes());
    }

    internal static Dictionary<string, string> Contents(Stream stream)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new TarReader(stream, leaveOpen: true);
        while (reader.GetNextEntry() is { } member)
        {
            if (member.EntryType == TarEntryType.SymbolicLink)
            {
                result.Add(member.Name, "->" + member.LinkName);
            }
            else if (member.DataStream is { } data)
            {
                using var text = new StreamReader(data);
                result.Add(member.Name, text.ReadToEnd());
            }
        }
        return result;
    }

    internal static MemoryStream Receive(byte[] data, string root, byte[] hash, int exit = 0, int limit = 1048576)
    {
        using var ssh = new Session(data, exit);
        var staging = new MemoryStream();
        try
        {
            SnapshotReceiver.Receive(new HelperClient(ssh), root, hash, staging, limit, Token);
            staging.Position = 0;
            return staging;
        }
        catch
        {
            staging.Dispose();
            throw;
        }
    }

    internal sealed class Session(byte[] data, int exit) : ISshSession, ISshCommand
    {
        public string HostKeySha256 => throw new NotSupportedException();

        public ISshCommand Start(string command, CancellationToken cancellationToken)
        {
            Assert.Equal(SnapshotWire.Command, command);
            return this;
        }

        public Stream Output { get; } = new MemoryStream(data);
        public long Buffered => 0;
        public SshExit WaitForExit() => new(exit, string.Empty);
        public void Dispose() => Output.Dispose();
    }
}
