using System.Security.Cryptography;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplateReaderTests
{
    [Fact]
    public async Task Offline_review_reads_once_and_uses_the_installed_version()
    {
        var token = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var draft = TemplateAuthor.Create("Reports", [new("docs", "folder", true)], [], new([], [], []));
        var package = TemplatePackage.Sign(TemplateDocument.WriteForReview(draft), key);
        string path = temp.Combine("reports.custos-template");
        await File.WriteAllBytesAsync(path, package, token);
        byte[] reviewed = await TemplateReader.ReadAsync(path, token);
        await File.WriteAllTextAsync(path, "file changed after opening", token);
        Assert.Equal(package, reviewed);
        Assert.Equal(draft.Id, TemplateReader.Inspect(reviewed, "2.0.0").Trust(TemplatePackage.Publisher(key)).Definition.Id);
        foreach (string version in new[] { "0.5.0", "1.9.9", "invalid" })
        {
            Assert.Equal("incompatible_client", Assert.Throws<TemplateException>(() =>
                TemplateReader.Inspect(reviewed, version)).Code);
        }
        if (Version.TryParse(CustosInfo.Version, out Version? installed) && installed >= new Version(2, 0, 0))
        {
            Assert.Equal(draft.Id, TemplateReader.Inspect(reviewed).Definition.Id);
        }
        else
        {
            Assert.Equal("incompatible_client", Assert.Throws<TemplateException>(() => TemplateReader.Inspect(reviewed)).Code);
        }
    }

    [Fact]
    public async Task Do_not_open_the_private_key_or_an_unbounded_source_as_a_template()
    {
        var token = TestContext.Current.CancellationToken;
        using var temp = new TempFolder();
        string key = temp.Combine("author.custos-key");
        string path = temp.Combine("reports.custos-template");
        await File.WriteAllTextAsync(key, "private marker", token);
        await File.WriteAllBytesAsync(path, new byte[TemplatePackage.MaxBytes + 1], token);
        foreach (string input in new[] { key, path, temp.Combine("missing.custos-template"), "relative.custos-template" })
        {
            var failure = await Assert.ThrowsAsync<TemplateException>(() => TemplateReader.ReadAsync(input, token));
            Assert.Equal("invalid_package", failure.Code);
            Assert.Null(failure.InnerException);
        }
        Assert.Equal("private marker", await File.ReadAllTextAsync(key, token));
    }
}
