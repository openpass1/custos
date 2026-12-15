using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class StrictSetTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly StrictMetadata Metadata = new("carbonio", Guid.NewGuid().ToString("D"), new string('A', 64),
        Guid.NewGuid().ToString("D"), DateTimeOffset.UtcNow, "lv-uuid", "xfs", ["/mail"], ["test component"]);
    private static readonly ApplicationReference Expected = new(Metadata.Kind, Metadata.PlanId);

    [Fact]
    public async Task Seal_reads_the_writers_sparse_tar_and_checks_each_copy_against_the_receipt()
    {
        string source = TestPlace.NewFolder("strict-source");
        string mail = Directory.CreateDirectory(Path.Combine(source, "mail")).FullName;
        string data = Path.Combine(mail, "письмо 1");
        File.WriteAllBytes(data, RandomNumberGenerator.GetBytes(256 * 1024 + 13));
        File.CreateHardLink(Path.Combine(mail, "another"), data);
        Directory.CreateSymbolicLink(Path.Combine(mail, "external"), "/absolute/path");
        using (var sparse = File.Create(Path.Combine(mail, "sparse")))
        {
            sparse.Position = 128 * 1024 * 1024;
            sparse.WriteByte(1);
        }
        File.WriteAllText(Path.Combine(source, "config"), "config");
        string directory = TestPlace.NewFolder("strict-set");
        var metadata = Metadata with { Roots = ["/mail", "/config"] };
        string archive = Path.Combine(directory, StrictSet.ArchiveName);
        await StrictArchive.WriteAsync(source, metadata.Roots, archive, () => true, Token);

        string digest = StrictSet.Seal(directory, metadata, Token, out long entries);
        Assert.Equal(6, entries);
        var listing = Tool.Run("tar", ["--list", "--gzip", "--file", archive]);
        Assert.Equal(0, listing.ExitCode);
        Assert.Equal(entries, listing.Output.Split('\n').LongLength);
        Assert.Contains("mail/sparse", listing.Output, StringComparison.Ordinal);
        string manifest = Path.Combine(directory, StrictSet.ManifestName);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(manifest));
        byte[] bytes = File.ReadAllBytes(manifest);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), digest);
        using var json = JsonDocument.Parse(bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive))), json.RootElement.GetProperty("archive_sha256").GetString());
        Assert.Equal(metadata.RunId, json.RootElement.GetProperty("metadata").GetProperty("run_id").GetString());
        Assert.False(json.RootElement.GetProperty("metadata").TryGetProperty("capture", out _));
        Assert.Equal("verified", Check(directory, digest));
        Assert.Throws<IOException>(() => StrictSet.Seal(directory, metadata, Token));
        string replica = TestPlace.NewFolder("strict-set-copy");
        foreach (string file in StrictSet.Files)
        {
            File.Copy(Path.Combine(directory, file), Path.Combine(replica, file));
        }
        Assert.Equal("verified", Check(replica, digest));
        File.AppendAllText(manifest, " ");
        Assert.Equal("mismatch", Check(directory, digest));
        Assert.Equal("verified", Check(replica, digest));
    }

    [Fact]
    public void A_v2_receipt_is_bound_to_the_exact_profile_and_capture_even_after_profile_retirement()
    {
        var application = ApplicationPolicy.Reference("retired-mail-lab", Metadata.PlanId, strict: true);
        var metadata = Metadata with { Kind = application.Kind, Capture = application.Capture };
        string directory = Archive();
        string digest = StrictSet.Seal(directory, metadata, Token);
        string path = Path.Combine(directory, StrictSet.ManifestName);
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var fields = json.RootElement.GetProperty("metadata");
        Assert.Equal(application.Kind, fields.GetProperty("kind").GetString());
        Assert.Equal("lvm", fields.GetProperty("capture").GetString());
        Assert.False(StrictSet.Supports(application));
        Assert.Equal("verified", Verify(application));
        Assert.Equal("mismatch", Verify(Expected));
        Assert.Equal("mismatch", Verify(application with { Kind = "other-mail" }));
        Assert.Equal("unknown", Verify(application with { Capture = "logical" }));
        Assert.Equal("unknown", Verify(application with { Capture = null }));
        Assert.Equal("unknown", Verify(application with { Version = 1 }));
        Assert.Equal("unknown", Verify(application with { Kind = "carbonio" }));
        Assert.Equal("unknown", Verify(application with { Kind = "../outside" }));
        Assert.Equal("unknown", Verify(application with { CredentialId = Guid.NewGuid().ToString("D") }));

        string Verify(ApplicationReference reference) => StrictSet.Check(directory, metadata.TaskId, reference, digest, Token);
    }

    [Theory]
    [InlineData("carbonio", "lvm")]
    [InlineData("wordpress", "lvm")]
    [InlineData("dovecot", null)]
    [InlineData("retired-mail-lab", null)]
    [InlineData("retired-mail-lab", "logical")]
    [InlineData("../outside", "lvm")]
    public void Invalid_profile_metadata_is_neither_published_nor_accepted_with_a_matching_digest(string kind, string? capture)
    {
        var invalid = Metadata with { Kind = kind, Capture = capture };
        string directory = Archive();
        string path = Path.Combine(directory, StrictSet.ManifestName);
        Assert.Throws<InvalidDataException>(() => StrictSet.Seal(directory, invalid, Token));
        Assert.False(File.Exists(path));

        StrictSet.Seal(directory, Metadata, Token);
        var original = JsonSerializer.Deserialize(File.ReadAllBytes(path), StrictJson.Default.StrictManifest)!;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(original with { Metadata = invalid }, StrictJson.Default.StrictManifest);
        File.WriteAllBytes(path, bytes);
        Assert.Equal("unknown", Check(directory, Convert.ToHexString(SHA256.HashData(bytes))));
    }

    [Fact]
    public void Ambiguous_profile_metadata_is_not_verified()
    {
        string directory = Archive();
        StrictSet.Seal(directory, Metadata, Token);
        string path = Path.Combine(directory, StrictSet.ManifestName);
        string original = File.ReadAllText(path);
        string duplicate = original.Replace("\"kind\":", "\"kind\": \"wordpress\", \"kind\":", StringComparison.Ordinal);
        File.WriteAllText(path, duplicate);
        string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Equal("incomplete", Check(directory, digest));
    }

    [Fact]
    public async Task Named_pipes_in_a_mail_spool_are_preserved_without_reading_the_pipe()
    {
        string source = TestPlace.NewFolder("strict-spool");
        string spool = Directory.CreateDirectory(Path.Combine(source, "mail", "public")).FullName;
        Assert.Equal(0, Tool.Run("mkfifo", [Path.Combine(spool, "pickup")]).ExitCode);
        string directory = TestPlace.NewFolder("strict-set");
        string archive = Path.Combine(directory, StrictSet.ArchiveName);
        await StrictArchive.WriteAsync(source, Metadata.Roots, archive, () => true, Token);
        string digest = StrictSet.Seal(directory, Metadata, Token);
        Assert.Equal("verified", Check(directory, digest));
        string restored = TestPlace.NewFolder("strict-unpack");
        Assert.Equal(0, Tool.Run("tar", ["-xzf", archive, "-C", restored]).ExitCode);
        Assert.Equal(0x1000U, Native.InspectMode(Path.Combine(restored, "mail/public/pickup"), out _) & 0xf000);
    }

    [Fact]
    public void Pax_attributes_can_contain_embedded_line_breaks()
    {
        string source = TestPlace.NewFolder("strict-source");
        Directory.CreateDirectory(Path.Combine(source, "mail"));
        File.WriteAllText(Path.Combine(source, "mail/file"), "message");
        string directory = TestPlace.NewFolder("strict-set");
        var tar = Tool.Run("tar", ["--create", "--format=pax", "--gzip",
            "--pax-option=SCHILY.acl.access:=user::rw-\ngroup::r--\nother::---\n,SCHILY.xattr.user.note:=one\ntwo",
            "--file", Path.Combine(directory, StrictSet.ArchiveName), "--directory", source, "--", "mail"]);
        Assert.Equal(0, tar.ExitCode);
        string digest = StrictSet.Seal(directory, Metadata, Token);
        Assert.Equal("verified", Check(directory, digest));
    }

    [Fact]
    public void Missing_truncated_corrupted_and_replaced_sets_are_not_verified()
    {
        string directory = Archive();
        string digest = StrictSet.Seal(directory, Metadata, Token);
        Assert.Equal("missing", Check(Path.Combine(directory, "absent"), digest));
        Assert.Equal("incomplete", Check(TestPlace.NewFolder("empty-set"), digest));
        Assert.Equal("unknown", Check(directory, ""));
        Assert.Equal("mismatch", StrictSet.Check(directory, Guid.NewGuid().ToString("D"), Expected, digest, Token));
        Assert.Equal("mismatch", StrictSet.Check(directory, Metadata.TaskId, Expected with { PlanId = new string('B', 64) }, digest, Token));
        Assert.Equal("unknown", StrictSet.Check(directory, Metadata.TaskId, Expected with { Kind = "wordpress" }, digest, Token));
        string path = Path.Combine(directory, StrictSet.ArchiveName);
        byte[] bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert.Equal("mismatch", Check(directory, digest));
        File.WriteAllBytes(path, bytes[..^1]);
        Assert.Equal("incomplete", Check(directory, digest));
        File.Delete(path);
        Assert.Equal("incomplete", Check(directory, digest));
        string replacement = Archive();
        string other = StrictSet.Seal(replacement, Metadata with { RunId = Guid.NewGuid().ToString("D") }, Token);
        Assert.Equal("verified", Check(replacement, other));
        Assert.Equal("mismatch", Check(replacement, digest));
    }

    [Theory]
    [InlineData(StrictSet.ArchiveName)]
    [InlineData(StrictSet.ManifestName)]
    public void Check_refuses_symlinks_even_when_their_contents_match(string name)
    {
        string directory = Archive();
        string digest = StrictSet.Seal(directory, Metadata, Token);
        string alias = Path.Combine(TestPlace.NewFolder("set-parent"), "alias");
        Directory.CreateSymbolicLink(alias, directory);
        Assert.Equal("incomplete", Check(alias, digest));
        string path = Path.Combine(directory, name);
        File.Move(path, path + ".real");
        File.CreateSymbolicLink(path, path + ".real");
        Assert.Equal("incomplete", Check(directory, digest));
    }

    [Theory]
    [InlineData("/absolute")]
    [InlineData("mail/../outside")]
    [InlineData("unselected/file")]
    [InlineData("mail/link/child")]
    [InlineData("mail/hardlink")]
    [InlineData("mail/through")]
    public void Seal_refuses_members_outside_the_roots_or_through_a_link(string name)
    {
        string directory = Archive(tar =>
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "mail/link") { LinkName = "/outside" });
            tar.WriteEntry(name switch
            {
                "mail/hardlink" => new PaxTarEntry(TarEntryType.HardLink, name) { LinkName = "../outside" },
                "mail/through" => new PaxTarEntry(TarEntryType.HardLink, name) { LinkName = "mail/link/child" },
                _ => new PaxTarEntry(TarEntryType.RegularFile, name),
            });
        });
        Assert.Throws<InvalidDataException>(() => StrictSet.Seal(directory, Metadata, Token));
        Assert.False(File.Exists(Path.Combine(directory, StrictSet.ManifestName)));
    }

    [Fact]
    public void Seal_requires_all_roots_both_tar_end_records_and_the_complete_gzip_trailer()
    {
        string directory = Archive();
        string path = Path.Combine(directory, StrictSet.ArchiveName);
        Assert.Throws<InvalidDataException>(() => StrictSet.Seal(directory, Metadata with { Roots = ["/mail", "/config"] }, Token));
        Assert.Throws<InvalidDataException>(() => StrictSet.Seal(directory, Metadata with { Roots = ["/mail", "/mail"] }, Token));
        Assert.Throws<InvalidDataException>(() => StrictSet.Seal(directory, Metadata with { Roots = ["/mail", "/mail/file"] }, Token));
        byte[] compressed = File.ReadAllBytes(path);
        File.WriteAllBytes(path, compressed[..^1]);
        Assert.Throws<InvalidDataException>(() => StrictSet.Seal(directory, Metadata, Token));

        using var raw = new MemoryStream();
        using (var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress))
        {
            gzip.CopyTo(raw);
        }
        using (var gzip = new GZipStream(File.Create(path), CompressionMode.Compress))
        {
            gzip.Write(raw.ToArray().AsSpan()[..^512]);
        }
        Assert.Throws<InvalidDataException>(() => StrictSet.Seal(directory, Metadata, Token));
        Assert.False(File.Exists(Path.Combine(directory, StrictSet.ManifestName)));
    }

    [Fact]
    public void Cancellation_is_not_a_bad_copy()
    {
        string directory = Archive();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => StrictSet.Seal(directory, Metadata, cancellation.Token));
        Assert.False(File.Exists(Path.Combine(directory, StrictSet.ManifestName)));
        string digest = StrictSet.Seal(directory, Metadata, Token);
        Assert.ThrowsAny<OperationCanceledException>(() => StrictSet.Check(directory, Metadata.TaskId, Expected, digest, cancellation.Token));
    }

    private static string Check(string directory, string digest) => StrictSet.Check(directory, Metadata.TaskId, Expected, digest, Token);

    private static string Archive(Action<TarWriter>? extra = null)
    {
        string directory = TestPlace.NewFolder("strict-set");
        using var gzip = new GZipStream(File.Create(Path.Combine(directory, StrictSet.ArchiveName)), CompressionMode.Compress);
        using var tar = new TarWriter(gzip);
        tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "mail/"));
        extra?.Invoke(tar);
        return directory;
    }
}
