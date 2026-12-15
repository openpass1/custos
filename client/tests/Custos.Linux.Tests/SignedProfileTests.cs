using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Custos.Linux.Profiles;

namespace Custos.Linux.Tests;

public sealed class SignedProfileTests
{
    // Independent OpenSSL fixture (prime256v1, pkey -pubout -outform DER,
    // dgst -sha256 -sign). The newline at the end of the source is signed too.
    private const string OpenSsl = """
        {
          "schema": 1,
          "key": "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE8JqiAakBe075YVvA0p51H+diFAWJjmts1/LhRGb7rWvqzvwXP+1h3Pw6QuNIUftWudg1F0Qtx0JzQSZ1FEw0sQ==",
          "profile": "eyJzY2hlbWEiOjEsImlkIjoic2lnbmVkLXdwIiwicmV2aXNpb24iOjIsIm5hbWUiOiJTaXRlIiwib3BlcmF0aW9ucyI6W3sib3AiOiJ3b3JkcHJlc3MuY29uZmlnIiwidmVyc2lvbiI6MX0seyJvcCI6ImNhcHR1cmUubG9naWNhbCIsInZlcnNpb24iOjF9XSwicmVzdG9yZSI6eyJlbiI6IlRlc3QiLCJydSI6IlRlc3QifX0K",
          "signature": "MEUCIEiMU51XbYgy1sqxgkg3V+WBRrs63x5UbmGcIjo9KmM6AiEAo101BgpgEzTCUMcoDjb3z78Gjogwq6nG/O56KYlrYU8="
        }
        """;

    internal static byte[] Sign(ECDsa signer, byte[] source) => Pack(signer.ExportSubjectPublicKeyInfo(), source,
        signer.SignData(source, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    private static byte[] Pack(byte[] key, byte[] source, byte[] signature) => Encoding.UTF8.GetBytes($$"""
        {"schema":1,"key":"{{Convert.ToBase64String(key)}}","profile":"{{Convert.ToBase64String(source)}}","signature":"{{Convert.ToBase64String(signature)}}"}
        """);

    private static void Reject(byte[] package, string code = "invalid_package")
    {
        var failure = Assert.Throws<ProfileException>(() => SignedProfile.Verify(package));
        Assert.Equal(code, failure.Code);
        Assert.Equal(code, failure.Message);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain("private-marker", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Reads_an_OpenSSL_package_without_reserializing_or_registering_the_recipe()
    {
        byte[] package = Encoding.UTF8.GetBytes(OpenSsl);
        var signed = SignedProfile.Verify(package);
        Assert.Equal("4F444DACB0D85BD95962FC4140280ADDA9063256E594EE0A25D3A96F1D4825F6", signed.Publisher);
        Assert.Equal("8E62C5D39CEE0DEAD1945A4786B1F0FEDC1F5B12B302591DB11C440C2DBF4DFD", signed.Profile.Digest);
        Assert.Equal("signed-wp", signed.Profile.Id);
        Assert.Equal(2, signed.Profile.Revision);
        Assert.Equal(ProfileStep.WordPressConfig, signed.Profile.Discovery);
        Assert.Null(ProfileCatalog.Find(signed.Profile.Id));
        Array.Clear(package);
        Assert.Equal((byte)'\n', signed.Source[^1]);
        Assert.Equal(signed.Profile.Pin, ProfileReader.Parse(signed.Source).Pin);
    }

    [Fact]
    public void Accepts_custom_database_and_mail_profiles_and_distinguishes_publishers()
    {
        using var first = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] source = Encoding.UTF8.GetBytes(ProfileReaderTests.Example());
        var a = SignedProfile.Verify(Sign(first, source));
        var b = SignedProfile.Verify(Sign(second, source));
        Assert.Equal(source, a.Source);
        Assert.Equal(a.Profile.Pin, b.Profile.Pin);
        Assert.NotEqual(a.Publisher, b.Publisher);
        Assert.Equal(ProfileStep.JsonDatabase, a.Profile.Discovery);
        Assert.Equal(2, a.Profile.Includes.Count);
        Assert.Equal(ProfileStep.LogicalCapture, a.Profile.Capture);

        var mail = Rename("dovecot");
        var signed = SignedProfile.Verify(Sign(first, mail));
        Assert.Equal(a.Publisher, signed.Publisher);
        Assert.Equal(ProfileStep.DovecotConfig, signed.Profile.Discovery);
    }

    [Theory]
    [InlineData("\"schema\": 1", "\"schema\": 2")]
    [InlineData("\"schema\": 1", "\"schema\": \"1\"")]
    [InlineData("\"schema\": 1", "\"schema\": 1.0")]
    [InlineData("\"schema\": 1", "\"schema\": 1, \"schema\": 1")]
    [InlineData("\"schema\": 1", "\"schema\": 1, \"ke\\u0079\": \"private-marker\"")]
    [InlineData("\"schema\": 1", "\"schema\": 1, \"destination\": \"private-marker\"")]
    [InlineData("\"schema\": 1,", "")]
    [InlineData("\"key\"", "\"Key\"")]
    [InlineData("\"profile\"", "\"other\"")]
    [InlineData("\"signature\"", "\"key\"")]
    [InlineData("MFkw", " MFkw")]
    [InlineData("sQ==", "sR==")]
    [InlineData("sQ==", "sQ")]
    [InlineData("eyJz", "ey\\tz")]
    [InlineData("eyJz", "ey\\ud800z")]
    [InlineData("MEUC", "private-marker")]
    [InlineData("{", "{/*private-marker*/")]
    [InlineData("}", ",}")]
    [InlineData("}", "}{}")]
    public void Requires_only_four_fields_and_canonical_base64(string before, string after)
    {
        Assert.Contains(before, OpenSsl, StringComparison.Ordinal);
        Reject(Encoding.UTF8.GetBytes(OpenSsl.Replace(before, after, StringComparison.Ordinal)));
    }

    [Fact]
    public void Rejects_invalid_text_shapes_and_non_string_fields()
    {
        Reject([]);
        Reject([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(OpenSsl)]);
        Reject([.. "{\"schema\":1,\"key\":\""u8, 0xff, .. "\",\"profile\":\"AA==\",\"signature\":\"AA==\"}"u8]);
        Reject("[]"u8.ToArray());
        Reject("""{"schema":1,"key":[],"profile":"AA==","signature":"AA=="}"""u8.ToArray());
        Reject("""{"schema":1,"key":"AA==","profile":null,"signature":"AA=="}"""u8.ToArray());
        Reject("""{"schema":1,"key":"AA==","profile":"AA==","signature":true}"""u8.ToArray());
    }

    [Fact]
    public void Limits_encoded_and_decoded_sizes_independently()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string example = ProfileReaderTests.Example();
        byte[] source = Encoding.UTF8.GetBytes(example);
        byte[] padded = [.. source, .. Enumerable.Repeat((byte)' ', ProfileReader.MaxBytes - source.Length)];
        Assert.Equal(padded, SignedProfile.Verify(Sign(signer, padded)).Source);
        Reject(Sign(signer, [.. padded, 32]));
        byte[] package = Encoding.UTF8.GetBytes(OpenSsl.PadRight(SignedProfile.MaxBytes));
        Assert.Equal("signed-wp", SignedProfile.Verify(package).Profile.Id);
        Reject([.. package, 32]);
        Reject(Pack(signer.ExportSubjectPublicKeyInfo(), source, new byte[73]));
    }

    [Fact]
    public void Only_a_canonical_named_P256_public_key_is_accepted()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var larger = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        byte[] source = Encoding.UTF8.GetBytes(ProfileReaderTests.Example());
        byte[] signature = signer.SignData(source, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        byte[] key = signer.ExportSubjectPublicKeyInfo();
        Reject(Pack(larger.ExportSubjectPublicKeyInfo(), source, signature));
        Reject(Pack([.. key, 0], source, signature));
        Reject(Pack(key[..^1], source, signature));
        Reject(Pack(key[^64..], source, signature));
        key[22] ^= 1; // changed curve OID
        Reject(Pack(key, source, signature));
        key[22] ^= 1;
        key.AsSpan()[^64..].Clear(); // point is not on the curve
        Reject(Pack(key, source, signature));
    }

    [Fact]
    public void The_signature_must_be_one_complete_DER_sequence()
    {
        using var document = JsonDocument.Parse(OpenSsl);
        var root = document.RootElement;
        byte[] key = root.GetProperty("key").GetBytesFromBase64();
        byte[] signature = root.GetProperty("signature").GetBytesFromBase64();
        byte[] source = root.GetProperty("profile").GetBytesFromBase64();
        Reject(Pack(key, source, new byte[7]));
        Reject(Pack(key, source, [.. signature, 0]), "invalid_signature");
        Reject(Pack(key, source, [0x30, 0x81, .. signature[1..]]), "invalid_signature");
    }

    [Fact]
    public void Signature_covers_every_source_byte_and_is_checked_before_the_profile()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] source = Encoding.UTF8.GetBytes(ProfileReaderTests.Example());
        byte[] key = signer.ExportSubjectPublicKeyInfo();
        byte[] signature = signer.SignData(source, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        Reject(Pack(key, [.. source, 32], signature), "invalid_signature");
        Reject(Pack(key, "private-marker"u8.ToArray(), signature), "invalid_signature");
        Reject(Pack(other.ExportSubjectPublicKeyInfo(), source, signature), "invalid_signature");
        Reject(Pack(key, source, signer.SignData(source, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation)), "invalid_signature");
        Reject(Pack(key, source, signer.SignData(source, HashAlgorithmName.SHA384,
            DSASignatureFormat.Rfc3279DerSequence)), "invalid_signature");
        signature[^1] ^= 1;
        Reject(Pack(key, source, signature), "invalid_signature");
    }

    [Fact]
    public void A_valid_signature_does_not_grant_built_in_ids_or_privileged_operations()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var profile in ProfileCatalog.All)
        {
            Reject(Sign(signer, ProfileCatalog.Source(profile.Id)), "reserved_profile");
        }
        Reject(Sign(signer, Rename("carbonio")), "restricted_operation");
        Reject(Sign(signer, Rename("nextcloud")), "invalid_profile");
    }

    [Fact]
    public void A_signature_does_not_relax_validation_or_allow_a_destination()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string example = ProfileReaderTests.Example();
        Reject(Sign(signer, "private-marker"u8.ToArray()), "invalid_json");
        Reject(Sign(signer, Encoding.UTF8.GetBytes(example.Replace("\"schema\": 1",
            "\"schema\": 1, \"destination\": \"private-marker\"", StringComparison.Ordinal))), "invalid_profile");
        Reject(Sign(signer, Encoding.UTF8.GetBytes(example.Replace("documents", "../private-marker", StringComparison.Ordinal))), "invalid_path");
        Reject(Sign(signer, Encoding.UTF8.GetBytes(example.Replace("capture.logical", "private-marker", StringComparison.Ordinal))), "incompatible_operation");
    }

    private static byte[] Rename(string id) => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ProfileCatalog.Source(id))
        .Replace($"\"id\": \"{id}\"", "\"id\": \"custom-example\"", StringComparison.Ordinal));
}
