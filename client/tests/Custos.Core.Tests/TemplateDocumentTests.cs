using System.Text;
using System.Text.Json;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplateDocumentTests
{
    private static readonly string[] MixedRequirements = ["db.sqlite", "files", "manual-quiesce", "masks"];

    private static TemplateDefinition Mixed() => new(
        Guid.Parse("936b86c8-0946-42ff-9812-b13af4a27b15"), 2, "Архив заказов 2.0", "2.0.0",
        [new TemplateSource("attachments", "folder", true)], [new TemplateDatabase("orders", "sqlite")],
        new TemplateFilters(["*.pdf", "Счета/20??/*.xml"], ["~$*", "*.tmp"], ["cache"]),
        "quiesce", ["files", "database", "verify"]);

    [Fact]
    public void A_database_and_attachments_declare_their_requirements_and_recovery_order()
    {
        byte[] source = TemplateDocument.Write(Mixed());
        using var json = JsonDocument.Parse(source);
        var root = json.RootElement;
        Assert.Equal("custos.backup-template", root.GetProperty("kind").GetString());
        Assert.Equal(MixedRequirements,
            root.GetProperty("requires").EnumerateArray().Select(value => value.GetString()));
        var read = TemplateDocument.Read(source);
        Assert.Equal(source, TemplateDocument.Write(read));
        Assert.Equal(Mixed().Title, read.Title);
        Assert.Equal(Mixed().RestoreSteps, read.RestoreSteps);
        Assert.Equal(Mixed().Sources, read.Sources);
        Assert.Equal(Mixed().Databases, read.Databases);
        Assert.Equal(Mixed().Filters.Include, read.Filters.Include);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)read.Filters.Include)[0] = "changed");
        Assert.IsNotType<string[]>(((System.Collections.ICollection)read.Filters.Include).SyncRoot);
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData(@"\\server\share\*")]
    [InlineData(@"C:\private\*")]
    [InlineData("D:/files")]
    [InlineData("*/../keys")]
    [InlineData("name/ /other")]
    [InlineData("folder//name")]
    [InlineData("folder/./*")]
    [InlineData("folder /test")]
    [InlineData("home/secret./docs")]
    [InlineData(".ssh/id_rsa")]
    [InlineData("S-1-5-21-1-2-3-1001/*")]
    [InlineData("192.0.2.1/*")]
    [InlineData("client-936b86c8-0946-42ff-9812-b13af4a27b15/*.log")]
    [InlineData("936b86c8094642ff9812b13af4a27b15/*.log")]
    [InlineData("~/.config")]
    [InlineData("$HOME/Files")]
    [InlineData("%APPDATA%/files")]
    [InlineData("*.ext\nrun")]
    [InlineData("a\u202eb")]
    [InlineData("a\u0000b")]
    [InlineData("*.doc;*")]
    public void Only_relative_portable_masks_are_accepted(string mask)
    {
        var definition = Mixed() with { Filters = new TemplateFilters([mask], [], []) };
        var error = Assert.Throws<TemplateException>(() => TemplateDocument.Write(definition));
        Assert.Equal("invalid_mask", error.Code);
    }

    [Theory]
    [InlineData("\"schema\":1", "\"schema\":2")]
    [InlineData("\"schema\":1", "\"schema\":1,\"schema\":1")]
    [InlineData("\"schema\":1", "\"schema\":1,\"taskId\":\"canary\"")]
    [InlineData("\"schema\":1", "\"schema\":1,\"workspace_helper\":true")]
    [InlineData("\"revision\":2", "\"revision\":0")]
    [InlineData("\"revision\":2", "\"rev\":2")]
    [InlineData("\"recursive\":true", "\"recursive\":true,\"path\":\"canary\"")]
    [InlineData("\"recursive\":true", "\"recursive\":true,\"snapshot_grant_id\":\"canary\"")]
    [InlineData("\"recursive\":true", "\"recursive\":true,\"credential_id\":\"canary\"")]
    [InlineData("\"recursive\":true", "\"recursive\":true,\"host_key_sha256\":\"canary\"")]
    [InlineData("\"recursive\":true", "\"recursive\":true,\"recursiv\\u0065\":false")]
    [InlineData("\"skipTemp\":true", "\"skipTemp\":true,\"command\":\"canary\"")]
    [InlineData("\"engine\":\"sqlite\"", "\"engine\":\"sqlite\",\"password\":\"canary\"")]
    [InlineData("\"orders\"", "\"attachments\"")]
    [InlineData("\"quiesce\"", "\"online\"")]
    [InlineData("\"manual-quiesce\"", "\"shell\"")]
    [InlineData("\"db.sqlite\"", "\"files\"")]
    [InlineData("\"db.sqlite\",", "")]
    [InlineData("\"verify\"", "\"execute\"")]
    [InlineData("\"folder\"", "\"ssh\"")]
    [InlineData("\"sqlite\"", "\"other\"")]
    [InlineData("\"2.0.0\"", "\"2.01.0\"")]
    [InlineData("\"2.0.0\"", "\"1.9.9\"")]
    public void An_untrusted_description_cannot_extend_or_weaken_the_contract(string original, string replacement)
    {
        string json = Encoding.UTF8.GetString(TemplateDocument.Write(Mixed()));
        Assert.Contains(original, json, StringComparison.Ordinal);
        byte[] changed = Encoding.UTF8.GetBytes(json.Replace(original, replacement, StringComparison.Ordinal));
        var error = Assert.Throws<TemplateException>(() => TemplateDocument.Read(changed));
        Assert.DoesNotContain("canary", error.Message, StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void Descriptions_are_bounded_and_do_not_accept_executable_or_local_fields()
    {
        var source = TemplateDocument.Write(Mixed());
        Assert.Throws<TemplateException>(() => TemplateDocument.Read([0xef, 0xbb, 0xbf, .. source]));
        Assert.Throws<TemplateException>(() => TemplateDocument.Read([.. source, .. source]));
        Assert.Throws<TemplateException>(() => TemplateDocument.Read(new byte[TemplateDocument.MaxBytes + 1]));
        Assert.Throws<TemplateException>(() => TemplateDocument.Read([0xff, 0xfe, 0x7b, 0x7d]));
        foreach (var invalid in new[]
        {
            Mixed() with { Id = Guid.Empty },
            Mixed() with { Title = "C:/private" },
            Mixed() with { Title = "orders@example.org" },
            Mixed() with { Title = "Folder 192.0.2.1" },
            Mixed() with { Title = "S-1-5-21-1-2-3-1001" },
            Mixed() with { Title = Mixed().Id.ToString() },
            Mixed() with { Sources = [new TemplateSource("customer/secret", "file", false)] },
            Mixed() with { Sources = [new TemplateSource("file", "file", true)] },
            Mixed() with { Filters = new TemplateFilters(["*.pdf", "*.PDF"], [], []) },
            Mixed() with { Sources = Enumerable.Range(0, 33).Select(i => new TemplateSource($"f{i}", "file", false)).ToList() },
            Mixed() with { RestoreSteps = ["database", "files", "verify"] },
        })
        {
            Assert.Throws<TemplateException>(() => TemplateDocument.Write(invalid));
        }
    }
}
