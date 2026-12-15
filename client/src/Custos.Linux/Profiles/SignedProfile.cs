using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Custos.Linux.Profiles;

// Verification establishes which key signed these exact profile bytes. The local
// administrator must independently trust its fingerprint before using the profile.
internal sealed record SignedProfile(ApplicationProfile Profile, byte[] Source, string Publisher)
{
    internal const int MaxBytes = 96 * 1024;

    internal static SignedProfile Verify(byte[] package)
    {
        if (package is not { Length: > 0 and <= MaxBytes } || package.AsSpan().StartsWith(Encoding.UTF8.Preamble))
        {
            throw new ProfileException("invalid_package");
        }

        try
        {
            using var document = JsonDocument.Parse(package, new JsonDocumentOptions { MaxDepth = 1, AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 4
                || !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out int version) || version != 1)
            {
                throw new ProfileException("invalid_package");
            }

            byte[] key = Decode(root, "key", 91);
            byte[] source = Decode(root, "profile", ProfileReader.MaxBytes);
            byte[] signature = Decode(root, "signature", 72);
            VerifySignature(key, source, signature);

            var profile = ProfileReader.Parse(source);
            if (ProfileCatalog.Find(profile.Id) is not null)
            {
                throw new ProfileException("reserved_profile");
            }
            // ProfileReader permits only include.file / include.directory between
            // discovery and capture. Keep built-in-only operations out of this ABI.
            if (profile.Capture != ProfileStep.LogicalCapture || (!profile.Discovery.IsDatabase()
                && profile.Discovery is not (ProfileStep.WordPressConfig or ProfileStep.DovecotConfig)))
            {
                throw new ProfileException("restricted_operation");
            }
            return new(profile, source, Convert.ToHexString(SHA256.HashData(key)));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException
            or FormatException or CryptographicException or NotSupportedException)
        {
            // Neither decoder nor crypto-provider diagnostics belong in the CLI or agent log.
            throw new ProfileException("invalid_package");
        }
    }

    private static byte[] Decode(JsonElement root, string name, int limit)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { Length: > 0 } text || text.Length > ((limit + 2) / 3) * 4)
        {
            throw new ProfileException("invalid_package");
        }
        byte[] bytes = Convert.FromBase64String(text);
        // FromBase64String also accepts whitespace and nonzero unused padding bits.
        if (bytes.Length > limit || Convert.ToBase64String(bytes) != text)
        {
            throw new ProfileException("invalid_package");
        }
        return bytes;
    }

    private static void VerifySignature(byte[] key, byte[] source, byte[] signature)
    {
        // RFC 5480: the DER header for id-ecPublicKey, named prime256v1 and
        // an uncompressed point is fixed. Only the two 32-byte coordinates vary.
        ReadOnlySpan<byte> header = [
            0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x02, 0x01,
            0x06, 0x08, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00, 0x04,
        ];
        if (key.Length != header.Length + 64 || !key.AsSpan().StartsWith(header) || signature.Length < 8)
        {
            throw new ProfileException("invalid_package");
        }
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(key, out int consumed);
        if (consumed != key.Length)
        {
            throw new ProfileException("invalid_package");
        }
        if (!verifier.VerifyData(source, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
        {
            throw new ProfileException("invalid_signature");
        }
    }
}
