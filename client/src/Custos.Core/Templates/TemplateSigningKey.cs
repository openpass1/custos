using System.Formats.Asn1;
using System.Security.Cryptography;

namespace Custos.Core.Templates;

/// <summary>Local author keys. Only the encrypted PKCS#8 file leaves the key creation method.</summary>
public static class TemplateSigningKey
{
    public const int MaxBytes = 4096;
    public const int MinimumPasswordLength = 12;

    private const int Iterations = 600_000;
    private const string Pbes2 = "1.2.840.113549.1.5.13";
    private const string Pbkdf2 = "1.2.840.113549.1.5.12";
    private const string HmacSha256 = "1.2.840.113549.2.9";
    private const string Aes256Cbc = "2.16.840.1.101.3.4.1.42";

    /// <summary>Create an independent P-256 publisher key and return its password-protected DER encoding.</summary>
    public static byte[] Create(string password)
    {
        CheckPassword(password);
        try
        {
            using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            byte[] encrypted = signer.ExportEncryptedPkcs8PrivateKey(password,
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, Iterations));
            CheckEnvelope(encrypted);
            return encrypted;
        }
        catch (Exception ex) when (KeyError(ex))
        {
            throw InvalidKey();
        }
    }

    /// <summary>Open a local key created by this client. The caller must dispose the returned signer.</summary>
    public static ECDsa Open(byte[] encrypted, string password)
    {
        CheckPassword(password);
        if (encrypted is not { Length: > 0 and <= MaxBytes })
        {
            throw InvalidKey();
        }

        // The metadata we checked must be the same metadata the provider uses for key derivation.
        byte[] snapshot = [.. encrypted];
        ECDsa? signer = null;
        try
        {
            CheckEnvelope(snapshot);
            signer = ECDsa.Create();
            signer.ImportEncryptedPkcs8PrivateKey(password, snapshot, out int consumed);
            if (consumed != snapshot.Length)
            {
                throw InvalidKey();
            }
            _ = TemplatePackage.Publisher(signer);
            var result = signer;
            signer = null;
            return result;
        }
        catch (Exception ex) when (KeyError(ex))
        {
            // A wrong password, damaged key and unsupported provider all have the same public error.
            throw InvalidKey();
        }
        finally
        {
            signer?.Dispose();
            CryptographicOperations.ZeroMemory(snapshot);
        }
    }

    private static void CheckPassword(string? password)
    {
        if (password is not { Length: >= MinimumPasswordLength } || string.IsNullOrWhiteSpace(password))
        {
            throw new TemplateException("invalid_password");
        }
    }

    // RFC 8018, Appendix A. Only accept the PBES2 parameters we emit. A size limit alone
    // cannot bound the iteration count requested by a small, damaged or substituted file.
    private static void CheckEnvelope(byte[] encrypted)
    {
        if (encrypted.Length > MaxBytes)
        {
            throw InvalidKey();
        }
        var input = new AsnReader(encrypted, AsnEncodingRules.DER);
        var key = input.ReadSequence();
        input.ThrowIfNotEmpty();
        var parameters = Parameters(key, Pbes2);
        var kdf = Parameters(parameters, Pbkdf2);
        if (kdf.ReadOctetString().Length != 16 || !kdf.TryReadInt32(out int rounds) || rounds != Iterations
            || (kdf.PeekTag() == Asn1Tag.Integer && (!kdf.TryReadInt32(out int keyLength) || keyLength != 32)))
        {
            throw InvalidKey();
        }
        var prf = kdf.ReadSequence();
        kdf.ThrowIfNotEmpty();
        if (prf.ReadObjectIdentifier() != HmacSha256)
        {
            throw InvalidKey();
        }
        if (prf.HasData)
        {
            prf.ReadNull();
        }
        prf.ThrowIfNotEmpty();

        var cipher = parameters.ReadSequence();
        parameters.ThrowIfNotEmpty();
        if (cipher.ReadObjectIdentifier() != Aes256Cbc || cipher.ReadOctetString().Length != 16)
        {
            throw InvalidKey();
        }
        cipher.ThrowIfNotEmpty();
        int length = key.ReadOctetString().Length;
        if (length == 0 || length % 16 != 0)
        {
            throw InvalidKey();
        }
        key.ThrowIfNotEmpty();
    }

    private static AsnReader Parameters(AsnReader parent, string algorithm)
    {
        var identifier = parent.ReadSequence();
        if (identifier.ReadObjectIdentifier() != algorithm)
        {
            throw InvalidKey();
        }
        var parameters = identifier.ReadSequence();
        identifier.ThrowIfNotEmpty();
        return parameters;
    }

    private static TemplateException InvalidKey() => new("invalid_signing_key");

    private static bool KeyError(Exception ex) =>
        ex is AsnContentException or CryptographicException or NotSupportedException or InvalidOperationException
            or ArgumentException or FormatException or OverflowException or TemplateException;
}
