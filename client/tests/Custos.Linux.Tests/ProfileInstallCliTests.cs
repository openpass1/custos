using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Linux.Cli;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Tests;

public sealed class ProfileInstallCliTests
{
    private static readonly string Approval = new('D', 64);
    private static readonly string Other = new('A', 64);

    [Theory]
    [InlineData("ghost", "database.json v2", "host=database.connection.host")]
    [InlineData("gitea", "database.ini v1", "port=host:port")]
    [InlineData("bookstack", "database.env v1", "name=DB_DATABASE")]
    [InlineData("bookstack", "guard.local_storage v1", "STORAGE_ATTACHMENT_TYPE=local_if_set")]
    [InlineData("gitea", "guard.local_storage v1", "repository.ROOT=marker")]
    [InlineData("bookstack", "database.env v1", "match.directory v1 · storage/uploads/files")]
    [InlineData("wikijs", "database.yaml v1", "port=db.port")]
    public async Task Inspection_prints_the_source_version_and_key_mapping(string id, string version, string field)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var result = await Run(["inspect"], SignedProfileTests.Sign(key, DatabaseConfigTests.Source(id)));
        Assert.Equal(0, result.Exit);
        Assert.Contains(version, result.Text, StringComparison.Ordinal);
        Assert.Contains(field, result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspection_verifies_the_signature_locally_and_does_not_confer_trust()
    {
        var fixture = Package();
        var result = await Run(["inspect"], fixture.Bytes);
        Assert.Equal(0, result.Exit);
        Assert.Empty(result.Errors);
        Assert.Contains(LinuxStrings.ProfileUntrusted, result.Text, StringComparison.Ordinal);
        Assert.Contains(fixture.Entry.Publisher, result.Text, StringComparison.Ordinal);
        Assert.Contains(fixture.Entry.Sha256, result.Text, StringComparison.Ordinal);
        Assert.Contains("database.json v1", result.Text, StringComparison.Ordinal);
        Assert.Contains("config/service.json", result.Text, StringComparison.Ordinal);
        Assert.Contains("include.directory v1 · documents", result.Text, StringComparison.Ordinal);
        Assert.Contains("include.file v1 · office.ini", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("--accept", result.Text, StringComparison.Ordinal);

        var forged = JsonNode.Parse(fixture.Bytes)!;
        forged["profile"] = Convert.ToBase64String("private-marker"u8);
        var invalid = await Run(["inspect"], Encoding.UTF8.GetBytes(forged.ToJsonString()));
        Assert.Equal(2, invalid.Exit);
        Assert.Empty(invalid.Text);
        Assert.Contains("invalid_signature", invalid.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("private-marker", invalid.Errors, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("inspect --help")]
    [InlineData("installed -h")]
    [InlineData("install --help")]
    public async Task Help_is_available_before_installing_the_agent(string command)
    {
        var result = await Run(command.Split(' '));
        Assert.Equal(0, result.Exit);
        Assert.Contains("--trust HEX", result.Text, StringComparison.Ordinal);
        Assert.Contains("--file PATH", result.Text, StringComparison.Ordinal);
        Assert.Contains("installed ID [--revision N]", result.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("inspect path")]
    [InlineData("installed ../private")]
    [InlineData("installed --revision 2")]
    [InlineData("installed sample --revision -1")]
    [InlineData("installed sample --revision 0")]
    [InlineData("installed sample --revision +1")]
    [InlineData("installed sample --revision 2147483648")]
    [InlineData("installed sample --revision 1 --revision 2")]
    [InlineData("install")]
    [InlineData("install --accept HEX")]
    [InlineData("install --trust private")]
    [InlineData("install --trust HEX --trust HEX")]
    [InlineData("install --trust HEX --accept private")]
    [InlineData("install --trust HEX --accept HEX --accept HEX")]
    [InlineData("install --trust HEX --file /private --file /private")]
    [InlineData("install --trust HEX --to /private")]
    public async Task Invalid_commands_neither_consume_input_nor_reach_the_service(string command)
    {
        var result = await Run(command.Replace("HEX", Other, StringComparison.Ordinal).Split(' '), "private"u8.ToArray());
        Assert.Equal(1, result.Exit);
        Assert.Equal(0, result.Consumed);
        Assert.Empty(result.Text);
        Assert.DoesNotContain("private", result.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_keys_and_oversized_input_are_rejected_locally()
    {
        var wrongKey = await Run(["install", "--trust", Other], Package().Bytes);
        Assert.Equal(2, wrongKey.Exit);
        Assert.Contains("untrusted_publisher", wrongKey.Errors, StringComparison.Ordinal);
        Assert.Empty(wrongKey.Text);
        foreach (string[] command in new string[][] { ["inspect"], ["install", "--trust", Other] })
        {
            var result = await Run(command, new byte[SignedProfile.MaxBytes + 30]);
            Assert.Equal(2, result.Exit);
            Assert.Equal(SignedProfile.MaxBytes + 1L, result.Consumed);
            Assert.Contains("package_too_large", result.Errors, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Preview_compares_the_entire_recipe_and_approval_requires_a_second_invocation()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var first = Package(key, 1);
        var next = Package(key, 2);
        var preview = await Run(["install", "--trust", next.Entry.Publisher.ToLowerInvariant()], next.Bytes, request =>
        {
            Assert.Equal("install", request.Action);
            Assert.Null(request.Accept);
            Assert.Equal(next.Bytes, request.Package);
            Assert.Equal(next.Entry.Publisher, request.Trust);
            return new("preview", [next.Entry], next.Source, first.Source, Approval);
        });
        Assert.Equal(0, preview.Exit);
        Assert.Empty(preview.Errors);
        Assert.Contains(LinuxStrings.ProfileComparison, preview.Text, StringComparison.Ordinal);
        Assert.Contains(next.Entry.Publisher, preview.Text, StringComparison.Ordinal);
        Assert.Contains("- SHA-256 · " + first.Entry.Sha256, preview.Text, StringComparison.Ordinal);
        Assert.Contains("+ SHA-256 · " + next.Entry.Sha256, preview.Text, StringComparison.Ordinal);
        Assert.Contains("- " + LinuxStrings.ProfileRevision + " · 1", preview.Text, StringComparison.Ordinal);
        Assert.Contains("+ " + LinuxStrings.ProfileRevision + " · 2", preview.Text, StringComparison.Ordinal);
        foreach (string part in new[] { first.Entry.Name, next.Entry.Name, "config/service.json", "config/new.json",
            "engine=driver, host=dbhost, port=dbport, name=dbname", "host=newhost", "documents", "office.ini", "invoices",
            "new.ini", "database.json v1", "capture.logical v1", "Restore both", "Восстановите оба",
            "Read the new guide", "Новая памятка", "--replace" })
        {
            Assert.Contains(part, preview.Text, StringComparison.Ordinal);
        }
        Assert.EndsWith("--accept " + Approval + Environment.NewLine, preview.Text, StringComparison.Ordinal);
        var installed = await Run(["install", "--accept", Approval.ToLowerInvariant(), "--trust", next.Entry.Publisher], next.Bytes,
            request =>
            {
                Assert.Equal(Approval, request.Accept);
                return new("installed", [next.Entry], next.Source);
            });
        Assert.Equal(0, installed.Exit);
        Assert.Contains(LinuxStrings.ProfileInstalled, installed.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Approval, installed.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Publisher_text_cannot_supply_an_extra_approval_instruction()
    {
        var doc = JsonNode.Parse(ProfileReaderTests.Example())!;
        doc["restore"]!["en"] = "Example: --accept " + Other;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var source = Encoding.UTF8.GetBytes(doc.ToJsonString());
        var package = SignedProfileTests.Sign(key, source);
        var entry = ProfileEdition.Describe(SignedProfile.Verify(package));
        var result = await Run(["install", "--trust", entry.Publisher], package,
            _ => new("preview", [entry], source, Approval: Approval));
        Assert.Equal(0, result.Exit);
        Assert.Contains(LinuxStrings.ProfileFirst, result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("--accept " + Other, result.Text, StringComparison.Ordinal);
        Assert.EndsWith("--accept " + Approval + Environment.NewLine, result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mismatched_and_unsolicited_service_responses_never_expose_approval_tokens()
    {
        var fixture = Package();
        var entry = fixture.Entry;
        var valid = new ProfileResponse("preview", [entry], fixture.Source, Approval: Approval);
        foreach (var response in new[]
        {
            valid with { Source = [.. fixture.Source, 32] },
            valid with { Items = [entry with { Name = "private" }] },
            valid with { Items = [entry with { Publisher = Other }] },
            valid with { Items = [entry with { Sha256 = Other }] },
            valid with { Items = [entry with { Revision = 42 }] },
            valid with { Items = [] },
            valid with { Previous = fixture.Source },
            valid with { Previous = "private"u8.ToArray() },
            valid with { Approval = "private\u001b[1m" },
            valid with { State = "installed", Approval = null },
            valid with { State = "error", Error = "private\u001b[1m" },
        })
        {
            var result = await Run(["install", "--trust", entry.Publisher], fixture.Bytes, _ => response);
            Assert.NotEqual(0, result.Exit);
            Assert.Empty(result.Text);
            Assert.DoesNotContain("private", result.Errors, StringComparison.Ordinal);
            Assert.DoesNotContain(Approval, result.Errors, StringComparison.Ordinal);
            Assert.DoesNotContain('\u001b', result.Errors);
        }
        var repeat = await Run(["install", "--trust", entry.Publisher, "--accept", Approval], fixture.Bytes, _ => valid);
        Assert.NotEqual(0, repeat.Exit);
        Assert.Empty(repeat.Text);
    }

    [Fact]
    public async Task Listing_and_selecting_revisions_preserve_the_original_profile_bytes()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var first = Package(key, 1);
        var next = Package(key, 2);
        var list = await Run(["installed"], null, request =>
        {
            Assert.Equal(new ProfileRequest("list"), request);
            return new("listed", [first.Entry, next.Entry]);
        });
        Assert.Equal(0, list.Exit);
        Assert.Contains(first.Entry.Sha256, list.Text, StringComparison.Ordinal);
        Assert.Contains(next.Entry.Sha256, list.Text, StringComparison.Ordinal);
        Assert.Contains(next.Entry.Publisher, list.Text, StringComparison.Ordinal);
        var latest = await Run(["installed", next.Entry.Id], null, request =>
        {
            Assert.Equal(new ProfileRequest("show", next.Entry.Id), request);
            return new("shown", [next.Entry], next.Source);
        });
        Assert.Equal(0, latest.Exit);
        Assert.Equal(next.Source, latest.Bytes);
        string[] command = ["installed", first.Entry.Id, "--revision", "1"];
        var original = await Run(command, null, request =>
        {
            Assert.Equal(new ProfileRequest("show", first.Entry.Id, 1), request);
            return new("shown", [first.Entry], first.Source);
        });
        Assert.Equal(0, original.Exit);
        Assert.Equal(first.Source, original.Bytes);
        var mismatch = await Run(command, null, _ => new("shown", [next.Entry], next.Source));
        Assert.NotEqual(0, mismatch.Exit);
        Assert.Empty(mismatch.Bytes);
    }

    [Fact]
    public async Task File_option_preserves_standard_input_and_refuses_a_directory_or_final_symlink()
    {
        var fixture = Package();
        string folder = TestPlace.NewFolder("signed-profile-cli");
        string path = Path.Combine(folder, "package.json");
        File.WriteAllBytes(path, fixture.Bytes);
        string link = path + ".link";
        File.CreateSymbolicLink(link, path);
        var result = await Run(Args(path), fixture.Bytes, request =>
        {
            Assert.Equal(fixture.Bytes, request.Package);
            return new("unchanged", [fixture.Entry], fixture.Source);
        });
        Assert.Equal(0, result.Exit);
        Assert.Equal(0, result.Consumed);
        Assert.Contains(LinuxStrings.ProfileUnchanged, result.Text, StringComparison.Ordinal);
        foreach (var invalid in new[] { link, folder, path + ".missing" })
        {
            var failure = await Run(Args(invalid), fixture.Bytes);
            Assert.Equal(1, failure.Exit);
            Assert.Equal(0, failure.Consumed);
            Assert.DoesNotContain(folder, failure.Errors, StringComparison.Ordinal);
        }

        string[] Args(string file) => ["install", "--file", file, "--trust", fixture.Entry.Publisher];
    }

    private static (byte[] Bytes, byte[] Source, ProfileEntry Entry) Package()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Package(signer, 1);
    }

    private static (byte[] Bytes, byte[] Source, ProfileEntry Entry) Package(ECDsa signer, int revision)
    {
        var doc = JsonNode.Parse(ProfileReaderTests.Example())!;
        if (revision == 2)
        {
            doc["revision"] = 2;
            doc["name"] = "Updated example";
            doc["operations"]![0]!["path"] = "config/new.json";
            doc["operations"]![0]!["keys"]!["host"] = "newhost";
            doc["operations"]![1]!["path"] = "invoices";
            doc["operations"]![2]!["path"] = "new.ini";
            doc["restore"]!["en"] = "Read the new guide";
            doc["restore"]!["ru"] = "Новая памятка";
        }
        byte[] source = Encoding.UTF8.GetBytes(doc.ToJsonString() + "\n\n");
        byte[] package = SignedProfileTests.Sign(signer, source);
        var signed = SignedProfile.Verify(package);
        return (package, source, ProfileEdition.Describe(signed));
    }

    private sealed record Result(int Exit, byte[] Bytes, string Errors, long Consumed)
    {
        internal string Text => Encoding.UTF8.GetString(Bytes);
    }

    private static async Task<Result> Run(string[] args, byte[]? bytes = null, Func<ProfileRequest, ProfileResponse>? send = null)
    {
        using var input = new MemoryStream(bytes ?? []);
        using var output = new MemoryStream();
        using var errors = new StringWriter(CultureInfo.InvariantCulture);
        int exit = await Commands.ProfileAsync(args, input, output, errors,
            request => Task.FromResult(send?.Invoke(request) ?? throw new InvalidOperationException("Unexpected service request.")));
        return new(exit, output.ToArray(), errors.ToString(), input.Position);
    }
}
