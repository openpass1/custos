using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplateFilesTests
{
    private const string Password = "test only от автора";

    private static TemplateDefinition Orders() => TemplateAuthor.Create("Заказы 2.0",
        [new TemplateSource("attachments", "folder", true)], [new TemplateDatabase("orders", "sqlite")],
        new TemplateFilters(["Счета/*.pdf"], ["~$*"], ["cache"]));

    [Fact]
    public void The_limit_applies_to_the_readable_UTF8_not_an_ASCII_escaped_copy()
    {
        var masks = Enumerable.Range(0, 60).Select(i => new string('я', 200) + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var draft = TemplateAuthor.Create("Документы", [new TemplateSource("docs", "folder", true)], [],
            new TemplateFilters(masks, [], []));
        Assert.Equal(masks, TemplateDocument.Read(TemplateDocument.WriteForReview(draft)).Filters.Include);
        Assert.Equal(masks, TemplateDocument.Read(TemplateDocument.Write(draft)).Filters.Include);
    }

    [Fact]
    public async Task A_new_template_publishes_the_reviewed_utf8_and_only_the_public_key()
    {
        var token = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        string key = temp.Combine("author.custos-key");
        string path = temp.Combine("orders.custos-template");
        var draft = Orders();
        Assert.NotEqual(Orders().Id, draft.Id);
        Assert.Equal("quiesce", draft.Consistency);
        byte[] reviewed = TemplateDocument.WriteForReview(draft);
        string display = Encoding.UTF8.GetString(reviewed);
        Assert.Contains("Заказы 2.0", display, StringComparison.Ordinal);
        Assert.Contains("Счета/*.pdf", display, StringComparison.Ordinal);
        Assert.Contains('\n', display);
        string publisher = await TemplateFiles.CreateKeyAsync(key, Password, token);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(key));
        }
        Assert.Equal(publisher, await TemplateFiles.FingerprintAsync(key, Password, token));
        byte[] input = [.. reviewed];
        var save = TemplateFiles.PublishAsync(path, input, key, Password, publisher, token);
        Array.Clear(input);
        Assert.Equal(publisher, await save);
        byte[] package = await File.ReadAllBytesAsync(path, token);
        var view = TemplatePackage.Inspect(package, new Version(2, 0)).Trust(publisher);
        Assert.Equal(draft.Id, view.Definition.Id);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(reviewed)), view.Digest);
        using var json = JsonDocument.Parse(package);
        Assert.Equal(reviewed, json.RootElement.GetProperty("template").GetBytesFromBase64());
        using var signer = TemplateSigningKey.Open(await File.ReadAllBytesAsync(key, token), Password);
        Assert.Equal(signer.ExportSubjectPublicKeyInfo(), json.RootElement.GetProperty("key").GetBytesFromBase64());
        Assert.Equal(2, Directory.GetFiles(temp.Path).Length);
    }

    [Fact]
    public async Task A_revision_keeps_the_original_file_and_signs_the_exact_reviewed_bytes_with_the_same_key()
    {
        var token = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        string key = temp.Combine("author.custos-key");
        string path = temp.Combine("first.custos-template");
        string next = temp.Combine("next.custos-template");
        var version = new Version(2, 0, 0);
        string publisher = await TemplateFiles.CreateKeyAsync(key, Password, token);
        await TemplateFiles.PublishAsync(path, TemplateDocument.WriteForReview(Orders()), key, Password, publisher, token);
        byte[] first = await File.ReadAllBytesAsync(path, token);
        var original = TemplatePackage.Inspect(first, version);
        var draft = TemplateAuthor.Revise(original, "Orders", [], original.Definition.Databases, new([], [], []));
        byte[] reviewed = TemplateDocument.WriteForReview(draft);

        var conflict = await Assert.ThrowsAsync<TemplateException>(() =>
            TemplateFiles.PublishRevisionAsync(path, reviewed, key, Password, original, token));
        Assert.Equal("file_exists", conflict.Code);
        byte[] input = [.. reviewed];
        var save = TemplateFiles.PublishRevisionAsync(next, input, key, Password, original, token);
        Array.Clear(input);
        Assert.Equal(publisher, await save);
        var published = TemplatePackage.Inspect(await File.ReadAllBytesAsync(next, token), version).Trust(publisher);
        Assert.Equal(original.Definition.Id, published.Definition.Id);
        Assert.Equal(2, published.Definition.Revision);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(reviewed)), published.Digest);
        Assert.Equal(first, await File.ReadAllBytesAsync(path, token));
        Assert.Equal(3, Directory.GetFiles(temp.Path).Length);
    }

    [Fact]
    public async Task Another_key_cannot_publish_a_revision_even_through_the_first_publication_method()
    {
        var token = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] package = TemplatePackage.Sign(TemplateDocument.Write(Orders()), signer);
        var original = TemplatePackage.Inspect(package, new Version(2, 0));
        var previous = original.Definition;
        var draft = TemplateAuthor.Revise(original, previous.Title, previous.Sources, previous.Databases, previous.Filters);
        byte[] reviewed = TemplateDocument.WriteForReview(draft);
        string key = temp.Combine("other.custos-key");
        string path = temp.Combine("revision.custos-template");
        string other = await TemplateFiles.CreateKeyAsync(key, Password, token);
        var changed = await Assert.ThrowsAsync<TemplateException>(() =>
            TemplateFiles.PublishRevisionAsync(path, reviewed, key, Password, original, token));
        Assert.Equal("signing_key_changed", changed.Code);
        var bypass = await Assert.ThrowsAsync<TemplateException>(() =>
            TemplateFiles.PublishAsync(path, reviewed, key, Password, other, token));
        Assert.Equal("invalid_revision", bypass.Code);
        Assert.Equal(key, Assert.Single(Directory.GetFiles(temp.Path)));
    }

    [Fact]
    public async Task A_substituted_id_client_or_revision_is_rejected_before_opening_a_key()
    {
        var token = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string key = temp.Combine("absent.custos-key");
        string path = temp.Combine("revision.custos-template");
        TemplateInspection Inspect(TemplateDefinition rules) =>
            TemplatePackage.Inspect(TemplatePackage.Sign(TemplateDocument.Write(rules), signer), new Version(2, 1));
        var original = Inspect(Orders() with { Revision = 7, MinimumClient = "2.1.0" });
        var next = original.Definition with { Revision = 8 };
        TemplateDefinition[] invalid =
        [
            next with { Id = Guid.NewGuid() }, next with { MinimumClient = "2.0.0" },
            next with { Revision = 6 }, original.Definition, next with { Revision = 9 },
        ];
        foreach (var draft in invalid)
        {
            var rejected = await Assert.ThrowsAsync<TemplateException>(() =>
                TemplateFiles.PublishRevisionAsync(path, TemplateDocument.WriteForReview(draft), key, Password, original, token));
            Assert.Equal("invalid_revision", rejected.Code);
        }
        var last = Inspect(next with { Revision = int.MaxValue });
        var overflow = await Assert.ThrowsAsync<TemplateException>(() =>
            TemplateFiles.PublishRevisionAsync(path, TemplateDocument.WriteForReview(next), key, Password, last, token));
        Assert.Equal("revision_overflow", overflow.Code);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task Replacing_the_key_after_review_or_entering_the_wrong_password_publishes_nothing()
    {
        var token = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        string key = temp.Combine("author.custos-key");
        string path = temp.Combine("orders.custos-template");
        byte[] reviewed = TemplateDocument.WriteForReview(Orders());
        string publisher = await TemplateFiles.CreateKeyAsync(key, Password, token);
        await File.WriteAllBytesAsync(key, TemplateSigningKey.Create(Password), token);
        var changed = await Assert.ThrowsAsync<TemplateException>(() =>
            TemplateFiles.PublishAsync(path, reviewed, key, Password, publisher, token));
        Assert.Equal("signing_key_changed", changed.Code);
        var wrong = await Assert.ThrowsAsync<TemplateException>(() =>
            TemplateFiles.PublishAsync(path, reviewed, key, Password + "?", publisher, token));
        Assert.Equal("invalid_signing_key", wrong.Code);
        Assert.Null(wrong.InnerException);
        Assert.Equal(key, Assert.Single(Directory.GetFiles(temp.Path)));
    }

    [Fact]
    public async Task Neither_key_nor_package_can_overwrite_a_file_or_leave_temporary_files()
    {
        var token = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        string key = temp.Combine("author.custos-key");
        string path = temp.Combine("orders.custos-template");
        string publisher = await TemplateFiles.CreateKeyAsync(key, Password, token);
        byte[] original = await File.ReadAllBytesAsync(key, token);
        await File.WriteAllTextAsync(path, "preserve", token);
        var duplicate = await Assert.ThrowsAsync<TemplateException>(() => TemplateFiles.CreateKeyAsync(key, Password, token));
        Assert.Equal("file_exists", duplicate.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(key, token));
        byte[] reviewed = TemplateDocument.WriteForReview(Orders());
        var conflict = await Assert.ThrowsAsync<TemplateException>(() =>
            TemplateFiles.PublishAsync(path, reviewed, key, Password, publisher, token));
        Assert.Equal("file_exists", conflict.Code);
        Assert.Equal("preserve", await File.ReadAllTextAsync(path, token));
        Assert.Equal(2, Directory.GetFiles(temp.Path).Length);
    }

    [Fact]
    public async Task Key_and_template_files_are_distinct_and_local_and_key_reads_are_bounded()
    {
        var token = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        string path = temp.Combine("test.custos-template");
        var error = await Assert.ThrowsAsync<TemplateException>(() => TemplateFiles.CreateKeyAsync(path, Password, token));
        Assert.Equal("key_write_failed", error.Code);
        Assert.False(File.Exists(path));
        string key = temp.Combine("oversized.custos-key");
        await File.WriteAllBytesAsync(key, new byte[TemplateSigningKey.MaxBytes + 1], token);
        foreach (string bad in new[] { key, path, "relative.custos-key", temp.Path })
        {
            var failure = await Assert.ThrowsAsync<TemplateException>(() => TemplateFiles.FingerprintAsync(bad, Password, token));
            Assert.Equal("invalid_signing_key", failure.Code);
            Assert.Null(failure.InnerException);
        }
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TemplateFiles.PublishAsync(path, TemplateDocument.WriteForReview(Orders()), key, Password, "x", cancelled.Token));
        Assert.Equal(key, Assert.Single(Directory.GetFiles(temp.Path)));
    }
}
