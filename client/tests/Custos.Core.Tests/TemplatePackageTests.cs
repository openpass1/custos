using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplatePackageTests
{
    private static readonly Version Client = new(2, 0, 0);

    private static TemplateDefinition Documents() => new(Guid.NewGuid(), 1, "Documents", "2.0.0",
        [new TemplateSource("docs", "folder", true)], [], new TemplateFilters([], ["*.tmp"], []), "files", ["files", "verify"]);

    private static byte[] Pack(byte[] key, byte[] source, byte[] signature) => Encoding.UTF8.GetBytes($$"""
        {"schema":1,"key":"{{Convert.ToBase64String(key)}}","template":"{{Convert.ToBase64String(source)}}","signature":"{{Convert.ToBase64String(signature)}}"}
        """);

    private static byte[] Signature(ECDsa signer, byte[] source) =>
        signer.SignData(source, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    private static void Reject(string code, Action action)
    {
        var exception = Assert.Throws<TemplateException>(action);
        Assert.Equal(code, exception.Code);
        Assert.Equal(code, exception.Message);
    }

    [Fact]
    public void The_public_key_and_DER_signature_verify_the_exact_reviewed_bytes()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var definition = Documents();
        byte[] reviewed = [.. TemplateDocument.Write(definition), (byte)'\n'];
        byte[] package = TemplatePackage.Sign(reviewed, signer);
        using var json = JsonDocument.Parse(package);
        var root = json.RootElement;
        Assert.Equal(4, root.GetPropertyCount());
        Assert.Equal(1, root.GetProperty("schema").GetInt32());
        byte[] key = root.GetProperty("key").GetBytesFromBase64();
        Assert.Equal(signer.ExportSubjectPublicKeyInfo(), key);
        Assert.Equal(reviewed, root.GetProperty("template").GetBytesFromBase64());
        Assert.True(signer.VerifyData(reviewed, root.GetProperty("signature").GetBytesFromBase64(),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

        var inspected = TemplatePackage.Inspect(package, Client);
        Assert.Equal(definition.Id, inspected.Definition.Id);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(key)), inspected.Publisher);
        Assert.Equal(TemplatePackage.Publisher(signer), inspected.Publisher);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(reviewed)), inspected.Digest);
        var compact = TemplatePackage.Inspect(TemplatePackage.Sign(TemplateDocument.Write(definition), signer), Client);
        Assert.NotEqual(compact.Digest, inspected.Digest);
    }

    [Fact]
    public void Trust_is_bound_to_the_inspected_content_and_a_full_independent_fingerprint()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] source = TemplateDocument.Write(Documents());
        byte[] package = TemplatePackage.Sign(source, signer);
        var view = TemplatePackage.Inspect(package, Client);
        var replacement = TemplatePackage.Inspect(TemplatePackage.Sign(source, other), Client);
        Array.Clear(source);
        Array.Clear(package);

        string expected = TemplatePackage.Publisher(signer);
        Assert.Equal(view.Digest, replacement.Digest);
        Reject("untrusted_publisher", () => replacement.Trust(expected));
        Reject("untrusted_publisher", () => view.Trust(expected[..16]));
        Reject("untrusted_publisher", () => view.Trust(expected + " "));
        Reject("untrusted_publisher", () => view.Trust(""));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)view.Definition.Filters.Exclude).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<TemplateSource>)view.Definition.Sources).Clear());

        var trusted = view.Trust(expected.ToLowerInvariant());
        Assert.Equal(expected, trusted.Publisher);
        Assert.Equal(view.Digest, trusted.Digest);
        Assert.Same(view.Definition, trusted.Definition);
        Assert.Equal("docs", Assert.Single(trusted.Definition.Sources).Slot);
        Assert.Equal("*.tmp", Assert.Single(trusted.Definition.Filters.Exclude));
    }

    [Fact]
    public void Client_compatibility_is_checked_at_inspection()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] package = TemplatePackage.Sign(TemplateDocument.Write(Documents()), signer);
        Assert.Equal("Documents", TemplatePackage.Inspect(package, new Version(2, 0)).Definition.Title);
        Reject("incompatible_client", () => TemplatePackage.Inspect(package, new Version(1, 99, 99)));
        var future = Documents() with { MinimumClient = "2.10.1" };
        byte[] next = TemplatePackage.Sign(TemplateDocument.Write(future), signer);
        Reject("incompatible_client", () => TemplatePackage.Inspect(next, new Version(2, 9, 99)));
        Reject("incompatible_client", () => TemplatePackage.Inspect(next, new Version(2, 10, 0, 99)));
        Assert.Equal(future.Id, TemplatePackage.Inspect(next, new Version(2, 10, 1)).Definition.Id);
    }

    [Fact]
    public void Substitution_of_content_key_or_signature_fails_before_interpreting_the_description()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] source = TemplateDocument.Write(Documents());
        byte[] key = signer.ExportSubjectPublicKeyInfo();
        byte[] signature = Signature(signer, source);
        Reject("invalid_signature", () => TemplatePackage.Inspect(Pack(key, [.. source, 32], signature), Client));
        Reject("invalid_signature", () => TemplatePackage.Inspect(Pack(key, "private-marker"u8.ToArray(), signature), Client));
        Reject("invalid_signature", () => TemplatePackage.Inspect(Pack(other.ExportSubjectPublicKeyInfo(), source, signature), Client));
        signature[^1] ^= 1;
        Reject("invalid_signature", () => TemplatePackage.Inspect(Pack(key, source, signature), Client));
    }

    [Fact]
    public void A_signed_application_profile_cannot_be_substituted_for_a_template()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] profile = """
            {"schema":1,"id":"signed-wp","revision":2,"name":"Site","operations":[{"op":"wordpress.config","version":1},
            {"op":"capture.logical","version":1}],"restore":{"en":"Test","ru":"Test"}}
            """u8.ToArray();
        Reject("invalid_template", () => TemplatePackage.Sign(profile, signer));
        byte[] relabelled = Pack(signer.ExportSubjectPublicKeyInfo(), profile, Signature(signer, profile));
        Reject("invalid_template", () => TemplatePackage.Inspect(relabelled, Client));
    }

    [Theory]
    [InlineData("\"schema\":1", "\"schema\":2")]
    [InlineData("\"schema\":1", "\"schema\":1.0")]
    [InlineData("\"template\"", "\"profile\"")]
    [InlineData("\"key\"", "\"Key\"")]
    [InlineData("\"key\":\"", "\"key\":\" ")]
    [InlineData("\"signature\":\"", "\"signature\":\"\\t")]
    [InlineData("{", "{\"ke\\u0079\":\"private-marker\",")]
    [InlineData("{", "{\"extra\":\"private-marker\",")]
    [InlineData("}", "}{}")]
    public void Requires_only_four_fields_and_canonical_base64(string before, string after)
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string package = Encoding.UTF8.GetString(TemplatePackage.Sign(TemplateDocument.Write(Documents()), signer));
        Assert.Contains(before, package, StringComparison.Ordinal);
        byte[] changed = Encoding.UTF8.GetBytes(package.Replace(before, after, StringComparison.Ordinal));
        Reject("invalid_package", () => TemplatePackage.Inspect(changed, Client));
    }

    [Fact]
    public void Rejects_other_curves_and_malformed_public_keys()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var larger = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        byte[] source = TemplateDocument.Write(Documents());
        Reject("invalid_package", () => TemplatePackage.Publisher(larger));
        Reject("invalid_package", () => TemplatePackage.Sign(source, larger));
        byte[] signature = Signature(signer, source);
        byte[] key = signer.ExportSubjectPublicKeyInfo();
        Reject("invalid_package", () => TemplatePackage.Inspect(Pack(larger.ExportSubjectPublicKeyInfo(), source, signature), Client));
        Reject("invalid_package", () => TemplatePackage.Inspect(Pack([.. key, 0], source, signature), Client));
        key.AsSpan()[^64..].Clear();
        Reject("invalid_package", () => TemplatePackage.Inspect(Pack(key, source, signature), Client));
    }

    [Fact]
    public void Limits_outer_package_and_decoded_document_independently()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] source = TemplateDocument.Write(Documents());
        byte[] padded = [.. source, .. Enumerable.Repeat((byte)' ', TemplateDocument.MaxBytes - source.Length)];
        byte[] package = TemplatePackage.Sign(padded, signer);
        byte[] full = [.. package, .. Enumerable.Repeat((byte)' ', TemplatePackage.MaxBytes - package.Length)];
        Assert.Equal("Documents", TemplatePackage.Inspect(full, Client).Definition.Title);
        Reject("invalid_package", () => TemplatePackage.Inspect([.. full, 32], Client));
        Reject("invalid_package", () => TemplatePackage.Inspect([.. Encoding.UTF8.Preamble, .. package], Client));
        Reject("invalid_package", () => TemplatePackage.Sign([.. padded, 32], signer));
        byte[] oversized = [.. padded, 32];
        byte[] packed = Pack(signer.ExportSubjectPublicKeyInfo(), oversized, Signature(signer, oversized));
        Reject("invalid_package", () => TemplatePackage.Inspect(packed, Client));
    }
}
