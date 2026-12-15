using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Backup;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

[Collection("Application planner")]
public sealed class LocalStorageTests
{
    private const string Db = "DB_CONNECTION=mysql\nDB_HOST=127.0.0.1\nDB_PORT=14306\nDB_DATABASE=custoslab\n";
    private const string Disks = "FILESYSTEM_DISK=local\nPROTECTED_DOWNLOAD_DISK=local\nDOCUMENT_DISK=local\nMULTI_DB_ENABLED=false\n";

    [Theory]
    [InlineData("STORAGE_TYPE=local\n", null)]
    [InlineData("STORAGE_TYPE=local\nSTORAGE_IMAGE_TYPE=local\nSTORAGE_ATTACHMENT_TYPE=local\n", null)]
    [InlineData("", LocalStorageRules.Unknown)]
    [InlineData("STORAGE_TYPE=\n", LocalStorageRules.Unknown)]
    [InlineData("STORAGE_TYPE=s3\n", LocalStorageRules.Outside)]
    [InlineData("STORAGE_TYPE=local\nSTORAGE_IMAGE_TYPE=s3\n", LocalStorageRules.Images)]
    [InlineData("STORAGE_TYPE=local\nSTORAGE_ATTACHMENT_TYPE=s3\n", LocalStorageRules.Attachments)]
    [InlineData("STORAGE_TYPE=local\nSTORAGE_ATTACHMENT_TYPE=\n", LocalStorageRules.Unknown)]
    [InlineData("STORAGE_TYPE=local\nSTORAGE_ATTACHMENT_TYPE_FILE=/tmp/other\n", LocalStorageRules.Override)]
    [InlineData("STORAGE_TYPE=local\nstorage_attachment_type=s3\n", LocalStorageRules.Override)]
    [InlineData("STORAGE_TYPE=local\nLARAVEL_STORAGE_PATH=/var/elsewhere\n", LocalStorageRules.Override)]
    [InlineData("STORAGE_TYPE=local\nAPP_CONFIG_CACHE=/tmp/other.php\n", LocalStorageRules.Override)]
    [InlineData("STORAGE_TYPE=local\nDB_HOST1=elsewhere.invalid\n", LocalStorageRules.Override)]
    public void The_effective_disk_of_each_data_class_must_be_accounted_for(string settings, string? issue)
    {
        var site = new Site("bookstack");
        var app = site.Read(Db + settings);
        Assert.Equal(issue, app.Issues.SingleOrDefault());
        Assert.Equal(issue is null, app.LocalStorage is not null);
        Assert.Equal(issue is null, app.Database is not null);
    }

    [Theory]
    [InlineData("FILESYSTEM_DISK=local", "FILESYSTEM_DISK=s3")]
    [InlineData("PROTECTED_DOWNLOAD_DISK=local", "PROTECTED_DOWNLOAD_DISK=s3")]
    [InlineData("DOCUMENT_DISK=local", "DOCUMENT_DISK=remote")]
    [InlineData("MULTI_DB_ENABLED=false", "MULTI_DB_ENABLED=true")]
    [InlineData("MULTI_DB_ENABLED=false", "MULTI_DB_ENABLED=false\nDB_DATABASE1=other")]
    public void Independent_disks_and_numbered_connections_cannot_be_ignored(string before, string after)
    {
        var site = new Site("invoice");
        Assert.Empty(site.Read(Db + Disks).Issues);
        var app = site.Read(Db + Disks.Replace(before, after, StringComparison.Ordinal));
        Assert.Single(app.Issues);
        Assert.Null(app.Database);
        Assert.Null(app.LocalStorage);
    }

    [Theory]
    [InlineData("[storage]\nSTORAGE_TYPE=minio")]
    [InlineData("[attachment]\nSTORAGE_TYPE=s3")]
    [InlineData("[attachment]\nPATH=/unapproved")]
    [InlineData("[lfs]\nPATH=../uploads")]
    [InlineData("[packages]\nPATH=other")]
    [InlineData("[picture]\nAVATAR_STORAGE_TYPE=remote")]
    [InlineData("[picture]\nREPOSITORY_AVATAR_UPLOAD_PATH=other")]
    [InlineData("[repo-archive]\nSTORAGE_TYPE=minio")]
    [InlineData("[security]\nSECRET_KEY_URI=file:/private-marker")]
    [InlineData("[Attachment]\npath=elsewhere")]
    public void An_optional_section_cannot_override_the_approved_tree(string contents)
    {
        var site = new Site("gitea");
        string input = DatabaseConfigTests.Ini + DatabaseConfigTests.GitPaths(site.Root);
        Assert.Empty(site.Read(input).Issues);
        Assert.Null(site.Read(input + contents).LocalStorage);
        Assert.Null(site.Read(input.Replace(site.Root, "/other", StringComparison.Ordinal)).Database);
        Assert.Null(site.Read(input.Replace("/repositories", "/uncovered", StringComparison.Ordinal)).Database);
    }

    [Theory]
    [InlineData("APP_KEY", "local")]
    [InlineData("DB_PASSWORD", "absent")]
    [InlineData("DESTINATION", "directory")]
    [InlineData("destination", "local")]
    [InlineData("bucket", "local")]
    [InlineData("../config", "absent")]
    [InlineData("STORAGE_TYPE", "s3")]
    [InlineData("STORAGE_TYPE", "s3://unapproved")]
    [InlineData("STORAGE_TYPE", "local_if_set")]
    [InlineData("STORAGE_TYPE", "LOCAL")]
    [InlineData("STORAGE_TYPE", "local\n--to other")]
    [InlineData("STORAGE_TYPE", "/etc")]
    [InlineData("STORAGE_TYPE", "marker")]
    [InlineData("storage.PATH", "absent")]
    public void Even_signed_rules_cannot_query_arbitrary_fields_or_supply_a_path_or_command(string key, string rule)
    {
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var document = Example();
        document["operations"]![2]!["fields"]![key] = rule;
        var signed = SignedProfileTests.Sign(signing, JsonSerializer.SerializeToUtf8Bytes(document));
        var error = Assert.Throws<ProfileException>(() => SignedProfile.Verify(signed));
        Assert.DoesNotContain("unapproved", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void One_guard_after_the_marker_with_explicit_requirements_and_sources()
    {
        var document = Example();
        var operations = document["operations"]!.AsArray();
        var guard = operations[2]!;
        operations.Insert(3, guard.DeepClone());
        Invalid();
        operations.RemoveAt(2);
        operations.Insert(4, guard);
        operations.RemoveAt(2);
        Invalid();
        operations.RemoveAt(3);
        operations.Insert(2, guard);
        guard["fields"] = new JsonObject();
        Invalid();
        guard["fields"] = new JsonObject { ["STORAGE_IMAGE_TYPE"] = "local_if_set" };
        Invalid();
        guard["fields"] = new JsonObject { ["STORAGE_TYPE"] = "local" };
        guard["version"] = 2;
        Invalid();
        guard["version"] = 1;
        operations.RemoveAt(4);
        operations.RemoveAt(3);
        operations.RemoveAt(1);
        Invalid();

        void Invalid() => Assert.Throws<ProfileException>(() => ProfileReader.Parse(JsonSerializer.SerializeToUtf8Bytes(document)));
    }

    [Fact]
    public void A_duplicate_field_including_an_escaped_alias_is_rejected()
    {
        string input = Encoding.UTF8.GetString(DatabaseConfigTests.Source("bookstack"));
        string json = input.Replace("\"STORAGE_TYPE\": \"local\"", "\"STORAGE_TYPE\": \"local\", \"STOR\\u0041GE_TYPE\": \"local\"", StringComparison.Ordinal);
        Assert.Equal("duplicate_property", Assert.Throws<ProfileException>(() => ProfileReader.Parse(Encoding.UTF8.GetBytes(json))).Code);
    }

    [Fact]
    public void Backward_compatible_revision_does_not_silently_acquire_a_new_operation()
    {
        var doc = Example();
        doc["operations"]!.AsArray().RemoveAt(2);
        doc["revision"] = 2;
        var old = ProfileReader.Parse(JsonSerializer.SerializeToUtf8Bytes(doc));
        var site = new Site("bookstack");
        Assert.NotEqual(old.Digest, site.Profile.Digest);
        var before = site.Read(Db, old);
        Assert.NotNull(before.Database);
        Assert.Null(before.LocalStorage);
        Assert.Null(site.Read(Db).Database);
    }

    [Theory]
    [InlineData("content")]
    [InlineData("restore-original")]
    [InlineData("inode")]
    [InlineData("symlink")]
    [InlineData("marker")]
    public void The_same_settings_and_marker_must_survive_until_publication(string change)
    {
        var site = new Site("bookstack");
        var witness = Assert.IsType<LocalStorageWitness>(site.Read(DatabaseConfigTests.Dotenv).LocalStorage);
        var token = TestContext.Current.CancellationToken;
        witness.Confirm(token);
        switch (change)
        {
            case "content":
                File.AppendAllText(site.Path, "STORAGE_IMAGE_TYPE=s3\n");
                break;
            case "restore-original":
                File.AppendAllText(site.Path, "STORAGE_IMAGE_TYPE=s3\n");
                File.WriteAllText(site.Path, DatabaseConfigTests.Dotenv);
                break;
            case "inode":
                File.Copy(site.Path, site.Path + ".new");
                File.Move(site.Path + ".new", site.Path, true);
                break;
            case "symlink":
                File.Move(site.Path, site.Path + ".old");
                File.CreateSymbolicLink(site.Path, site.Path + ".old");
                break;
            case "marker":
                Directory.Delete(Path.Combine(site.Root, "storage/uploads/files"));
                break;
        }
        var error = Assert.Throws<BackupException>(() => witness.Confirm(token));
        Assert.Equal(LinuxStrings.AppStorageChanged, error.Message);
        Assert.DoesNotContain("private-marker", error.ToString(), StringComparison.Ordinal);
        Assert.ThrowsAny<OperationCanceledException>(() => witness.Confirm(new CancellationToken(canceled: true)));
    }

    private static JsonNode Example() => JsonNode.Parse(DatabaseConfigTests.Source("bookstack"))!;

    private sealed class Site
    {
        internal readonly string Root = TestPlace.NewFolder("storage-guard");
        internal readonly ApplicationProfile Profile;
        internal readonly string Path;

        internal Site(string id)
        {
            Profile = ProfileReader.Parse(DatabaseConfigTests.Source(id));
            Path = System.IO.Path.Combine(Root, Profile.Config!.Path);
            foreach (var included in Profile.Includes)
            {
                Directory.CreateDirectory(System.IO.Path.Combine(Root, included.Path));
            }
            Directory.CreateDirectory(System.IO.Path.Combine(Root, Profile.Config.MarkerDirectory!));
        }

        internal AppDefinition Read(string contents, ApplicationProfile? profile = null)
        {
            File.WriteAllText(Path, contents);
            return ProfileDiscovery.Read(profile ?? Profile, Root, new AppFiles(Root, TestContext.Current.CancellationToken));
        }
    }
}
