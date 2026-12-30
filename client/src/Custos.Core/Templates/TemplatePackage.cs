using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Custos.Core.Templates;

/// <summary>Verified content. The signer still needs independent confirmation by the recipient.</summary>
public sealed class TemplateInspection
{
    private readonly byte[] _package;

    internal TemplateInspection(TemplateDefinition definition, string publisher, string digest, byte[] snapshot)
    {
        Definition = definition;
        Publisher = publisher;
        Digest = digest;
        _package = snapshot;
    }

    // Keep the exact, already verified envelope. Re-encoding the definition may change the signed bytes.
    internal byte[] CopyPackage() => [.. _package];

    public TemplateDefinition Definition { get; }
    public string Publisher { get; }
    public string Digest { get; }

    /// <summary>Use the full SHA-256 fingerprint obtained separately from the template file.</summary>
    public TrustedTemplate Trust(string expectedPublisher)
    {
        if (!string.Equals(expectedPublisher, Publisher, StringComparison.OrdinalIgnoreCase))
        {
            throw new TemplateException("untrusted_publisher");
        }
        return new TrustedTemplate(this);
    }
}

/// <summary>The same immutable description that was inspected, with its publisher confirmed.</summary>
public sealed class TrustedTemplate
{
    private readonly TemplateInspection _inspection;

    internal TrustedTemplate(TemplateInspection inspection) => _inspection = inspection;

    public TemplateDefinition Definition => _inspection.Definition;
    public string Publisher => _inspection.Publisher;
    public string Digest => _inspection.Digest;

    internal byte[] CopyPackage() => _inspection.CopyPackage();
}

/// <summary>Signs and verifies the exact UTF-8 bytes of a portable template without accessing local resources.</summary>
public static class TemplatePackage
{
    public const int MaxBytes = 96 * 1024;
    private const int PublicKeyBytes = 91;
    private const int MaxSignatureBytes = 72;
    private const DSASignatureFormat SignatureFormat = DSASignatureFormat.Rfc3279DerSequence;

    public static string Publisher(ECDsa signer) => Digest(PublicKey(signer));

    public static byte[] Sign(byte[] reviewedPayload, ECDsa signer)
    {
        if (reviewedPayload is not { Length: > 0 and <= TemplateDocument.MaxBytes })
        {
            throw new TemplateException("invalid_package");
        }

        // Check and sign one owned snapshot. Re-serializing it would change the bytes shown to the author.
        byte[] source = [.. reviewedPayload];
        _ = TemplateDocument.Read(source);
        byte[] key = PublicKey(signer);
        byte[] signature;
        try
        {
            signature = signer.SignData(source, HashAlgorithmName.SHA256, SignatureFormat);
        }
        catch (Exception ex) when (IsProviderError(ex))
        {
            throw new TemplateException("invalid_package");
        }
        Verify(key, source, signature);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", 1);
            writer.WriteBase64String("key", key);
            writer.WriteBase64String("template", source);
            writer.WriteBase64String("signature", signature);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    public static TemplateInspection Inspect(byte[] package, Version clientVersion)
    {
        ArgumentNullException.ThrowIfNull(clientVersion);
        if (package is not { Length: > 0 and <= MaxBytes })
        {
            throw new TemplateException("invalid_package");
        }

        byte[] snapshot = [.. package];
        if (snapshot.AsSpan().StartsWith(Encoding.UTF8.Preamble))
        {
            throw new TemplateException("invalid_package");
        }
        try
        {
            using var document = JsonDocument.Parse(snapshot, new JsonDocumentOptions { MaxDepth = 1 });
            var root = document.RootElement;
            // All four distinct names are mandatory. Counting every property also rejects duplicate names.
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4
                || !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out int version) || version != 1)
            {
                throw new TemplateException("invalid_package");
            }

            byte[] key = Decode(root, "key", PublicKeyBytes);
            byte[] source = Decode(root, "template", TemplateDocument.MaxBytes);
            byte[] signature = Decode(root, "signature", MaxSignatureBytes);
            Verify(key, source, signature);
            var definition = TemplateDocument.Read(source);
            if (!Version.TryParse(definition.MinimumClient, out var minimum) || Normalize(clientVersion) < Normalize(minimum))
            {
                throw new TemplateException("incompatible_client");
            }
            return new TemplateInspection(definition, Digest(key), Digest(source), snapshot);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            // Decoder diagnostics can include untrusted input.
            throw new TemplateException("invalid_package");
        }
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] Decode(JsonElement root, string name, int limit)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { Length: > 0 } text || text.Length > ((limit + 2) / 3) * 4)
        {
            throw new TemplateException("invalid_package");
        }
        byte[] bytes = Convert.FromBase64String(text);
        if (bytes.Length > limit || Convert.ToBase64String(bytes) != text)
        {
            throw new TemplateException("invalid_package");
        }
        return bytes;
    }

    private static byte[] PublicKey(ECDsa signer)
    {
        ArgumentNullException.ThrowIfNull(signer);
        try
        {
            byte[] key = signer.ExportSubjectPublicKeyInfo();
            RequireP256(key);
            return key;
        }
        catch (Exception ex) when (IsProviderError(ex))
        {
            throw new TemplateException("invalid_package");
        }
    }

    private static void RequireP256(byte[] key)
    {
        // RFC 5480 SubjectPublicKeyInfo for named prime256v1 with an uncompressed point.
        ReadOnlySpan<byte> header = [
            0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x02, 0x01,
            0x06, 0x08, 0x2a, 0x86, 0x48, 0xce, 0x3d, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00, 0x04,
        ];
        if (key.Length != PublicKeyBytes || !key.AsSpan().StartsWith(header))
        {
            throw new TemplateException("invalid_package");
        }
    }

    private static void Verify(byte[] key, byte[] source, byte[] signature)
    {
        RequireP256(key);
        if (signature.Length is < 8 or > MaxSignatureBytes)
        {
            throw new TemplateException("invalid_package");
        }
        try
        {
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(key, out int consumed);
            if (consumed != key.Length)
            {
                throw new TemplateException("invalid_package");
            }
            if (!verifier.VerifyData(source, signature, HashAlgorithmName.SHA256, SignatureFormat))
            {
                throw new TemplateException("invalid_signature");
            }
        }
        catch (Exception ex) when (IsProviderError(ex))
        {
            throw new TemplateException("invalid_package");
        }
    }

    private static bool IsProviderError(Exception ex) =>
        ex is CryptographicException or NotSupportedException or InvalidOperationException or ArgumentException;
}
