using System.Security.Cryptography;
using System.Text;
using Custos.Core.Model;
using Custos.Core.Templates;

namespace Custos.Linux.Tests;

public sealed partial class TemplateExchangeTests
{
    private static async Task PublishAsync(CancellationToken token)
    {
        const string marker = "AUTHOR-LOCAL-";
        var task = new TaskDefinition
        {
            Name = marker + "task", Comment = marker + "comment", UpdatedBy = marker + "user",
            Sources = [new() { Path = Path.Combine(TestPlace.Root, marker + "documents"), Recursive = true }],
            DbServers = [new() { Engine = DbEngines.Sqlite, DatabasePath = Path.Combine(TestPlace.Root, marker + "shop.db") }],
            Filters = new() { Include = ["*.txt"], Exclude = [], ExcludeDirs = [] },
            Destinations = [new()
            {
                Kind = DestinationKinds.Sftp, Host = marker + "server", Path = "/" + marker + "storage",
                CredentialId = marker + "credential",
            }],
            Events = new() { Pre = [new() { Command = marker + "command", Args = marker + "argument" }] },
            Archive = new() { PasswordCredentialId = marker + "password" },
        };
        var draft = TemplateAuthor.FromTask(task, "Orders and documents", [0], [0], includeFilters: true);
        // The author edits the generated public labels before the first review.
        var first = draft with
        {
            Sources = [Assert.Single(draft.Sources) with { Slot = "attachments" }],
            Databases = [Assert.Single(draft.Databases) with { Slot = "orders" }],
        };

        string key = Path.Combine(TestPlace.Root, "publisher" + TemplateFiles.KeyExtension);
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string publisher = await TemplateFiles.CreateKeyAsync(key, password, token);
        string[] local = [marker, TestPlace.Root, password, task.Id, task.Sources[0].Id, task.DbServers[0].Id, task.Destinations[0].Id];
        byte[] reviewed = TemplateDocument.WriteForReview(first);
        Assert.Equal(publisher, await TemplateFiles.PublishAsync(Package(1), reviewed, key, password, publisher, token));
        var original = await AuthorInspectAsync(1, publisher, reviewed, local, token);

        var rules = original.Definition;
        var next = TemplateAuthor.Revise(original, rules.Title, rules.Sources, rules.Databases,
            rules.Filters with { Include = [.. rules.Filters.Include, "*.pdf"] });
        reviewed = TemplateDocument.WriteForReview(next);
        Assert.Equal(publisher, await TemplateFiles.PublishRevisionAsync(Package(2), reviewed, key, password, original, token));
        var revision = await AuthorInspectAsync(2, publisher, reviewed, local, token);
        Assert.Equal(rules.Id, revision.Definition.Id);
        Assert.NotEqual(original.Digest, revision.Digest);
        await File.WriteAllTextAsync(PublisherFile, publisher, token);
    }

    private static async Task<TemplateInspection> AuthorInspectAsync(int version, string publisher,
        byte[] reviewed, string[] local, CancellationToken token)
    {
        var package = await TemplateReader.ReadAsync(Package(version), token);
        var inspection = TemplateReader.Inspect(package, "2.0.0");
        // The signed document is base64 in the envelope. Check its exact bytes as well as the outer file,
        // without printing either the private markers or the exported data on failure.
        Assert.Equal(Convert.ToHexString(SHA256.HashData(reviewed)), inspection.Digest);
        string document = Encoding.UTF8.GetString(reviewed);
        string envelope = Encoding.UTF8.GetString(package);
        bool leaked = local.Any(value => document.Contains(value, StringComparison.Ordinal)
            || envelope.Contains(value, StringComparison.Ordinal));
        Assert.False(leaked, "A local author field was published.");

        var rules = inspection.Trust(publisher).Definition;
        Assert.NotEqual(Guid.Empty, rules.Id);
        Assert.Equal(version, rules.Revision);
        Assert.Equal(new TemplateSource("attachments", SourceKinds.Folder, true), Assert.Single(rules.Sources));
        Assert.Equal(new TemplateDatabase("orders", DbEngines.Sqlite), Assert.Single(rules.Databases));
        Assert.Equal("quiesce", rules.Consistency);
        Assert.Equal(["files", "database", "verify"], rules.RestoreSteps);
        string[] masks = version == 1 ? ["*.txt"] : ["*.txt", "*.pdf"];
        Assert.Equal(masks, rules.Filters.Include);
        Assert.Empty(rules.Filters.Exclude);
        Assert.Empty(rules.Filters.ExcludeDirs);
        return inspection;
    }
}
