using System.Security.Cryptography;
using Custos.Core.Templates;

namespace Custos.Core.Tests;

public sealed class TemplateSigningKeyTests
{
    private const string Password = "Локальный ключ автора";
    private const int Iterations = 600_000;

    [Fact]
    public void Created_key_opens_as_encrypted_PKCS8_and_signs_as_the_same_publisher()
    {
        byte[] encrypted = TemplateSigningKey.Create(Password);
        Assert.InRange(encrypted.Length, 1, TemplateSigningKey.MaxBytes);
        using var native = ECDsa.Create();
        native.ImportEncryptedPkcs8PrivateKey(Password, encrypted, out int consumed);
        Assert.Equal(encrypted.Length, consumed);
        Assert.Equal(256, native.KeySize);

        using var signer = TemplateSigningKey.Open(encrypted, Password);
        var template = new TemplateDefinition(Guid.NewGuid(), 1, "Documents", "2.0.0",
            [new TemplateSource("docs", "folder", true)], [], new TemplateFilters([], ["*.tmp"], []), "files", ["files", "verify"]);
        byte[] package = TemplatePackage.Sign(TemplateDocument.Write(template), signer);
        var trusted = TemplatePackage.Inspect(package, new Version(2, 0, 0)).Trust(TemplatePackage.Publisher(native));
        Assert.Equal(template.Id, trusted.Definition.Id);

        using var second = TemplateSigningKey.Open(TemplateSigningKey.Create(Password), Password);
        Assert.NotEqual(trusted.Publisher, TemplatePackage.Publisher(second));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345678901")]
    [InlineData("            ")]
    [InlineData("\t\t          \u2003")]
    public void Short_or_blank_passwords_are_rejected_before_key_processing(string password)
    {
        Assert.Equal(12, TemplateSigningKey.MinimumPasswordLength);
        var error = Assert.Throws<TemplateException>(() => TemplateSigningKey.Create(password));
        Assert.Equal("invalid_password", error.Code);
        Reject([], password, "invalid_password");
    }

    [Fact]
    public void A_password_at_the_minimum_length_is_used_verbatim()
    {
        const string password = "twelve chars";
        Assert.Equal(TemplateSigningKey.MinimumPasswordLength, password.Length);
        byte[] encrypted = TemplateSigningKey.Create(password);
        using var signer = TemplateSigningKey.Open(encrypted, password);
        Assert.Equal(256, signer.KeySize);
        Reject(encrypted, password + " ");
    }

    [Fact]
    public void Wrong_password_and_invalid_files_have_only_one_public_error()
    {
        byte[] encrypted = TemplateSigningKey.Create(Password);
        Reject(encrypted, "other private password");
        Reject([]);
        Reject("private-marker"u8.ToArray());
        Reject([.. encrypted, 0]);
        Reject([.. encrypted, .. encrypted]);
        Reject(encrypted[..^1]);
        Reject(new byte[TemplateSigningKey.MaxBytes + 1]);
    }

    [Fact]
    public void Another_EC_curve_is_rejected_even_with_the_expected_protection()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Reject(signer.ExportEncryptedPkcs8PrivateKey(Password,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, Iterations)));
    }

    [Fact]
    public void Only_the_local_key_protection_parameters_are_accepted()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] Export(PbeEncryptionAlgorithm algorithm, HashAlgorithmName hash, int iterations) =>
            signer.ExportEncryptedPkcs8PrivateKey(Password, new PbeParameters(algorithm, hash, iterations));

        using var accepted = TemplateSigningKey.Open(Export(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, Iterations), Password);
        Assert.Equal(TemplatePackage.Publisher(signer), TemplatePackage.Publisher(accepted));
        // A valid key just above the bound tests the limit without requesting excessive work in a regression.
        Reject(Export(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, Iterations + 1));
        Reject(Export(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, Iterations - 1));
        Reject(Export(PbeEncryptionAlgorithm.Aes128Cbc, HashAlgorithmName.SHA256, Iterations));
        Reject(Export(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA512, Iterations));
    }

    private static void Reject(byte[] data, string password = Password, string code = "invalid_signing_key")
    {
        var error = Assert.Throws<TemplateException>(() =>
        {
            using var unexpected = TemplateSigningKey.Open(data, password);
        });
        Assert.Equal(code, error.Code);
        Assert.Equal(code, error.Message);
        Assert.Null(error.InnerException);
    }
}
