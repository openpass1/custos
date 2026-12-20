using System.Security.Cryptography;
using System.Text;

namespace Custos.Core.Remote;

/// <summary>One forced operation with a per-key permission, followed by a receipt after cleanup.</summary>
internal static class SnapshotWire
{
    internal const string Command = "snapshot-v2";
    internal const int BlockLimit = 64 * 1024;
    internal static ReadOnlySpan<byte> Magic => "CUSTOS-SNAPSHOT-2.1\n"u8;
    internal static ReadOnlySpan<byte> DatabaseMagic => "CUSTOS-SQL-2.2\n"u8;
    internal static ReadOnlySpan<byte> SqliteMagic => "CUSTOS-SQLITE-2.3\n"u8;
    internal const string DatabaseCommand = "snapshot-db-v2:";

    internal static bool ValidId(string? id) => id is { Length: 64 }
        && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static string? DatabaseId(string? operation) =>
        operation is { Length: 79 } && operation.StartsWith(DatabaseCommand, StringComparison.Ordinal)
            && ValidId(operation[DatabaseCommand.Length..]) ? operation[DatabaseCommand.Length..] : null;

    internal static byte[] DatabasePin(ReadOnlySpan<byte> pin, string id) => ExportPin(DatabaseMagic, pin, id);
    internal static byte[] SqlitePin(ReadOnlySpan<byte> pin, string id) => ExportPin(SqliteMagic, pin, id);

    private static byte[] ExportPin(ReadOnlySpan<byte> magic, ReadOnlySpan<byte> pin, string id)
    {
        if (pin.Length != 32 || !ValidId(id))
        {
            throw new InvalidDataException();
        }
        Span<byte> data = stackalloc byte[magic.Length + 64];
        magic.CopyTo(data);
        pin.CopyTo(data[magic.Length..]);
        Convert.FromHexString(id).CopyTo(data[^32..]);
        return SHA256.HashData(data);
    }

    // Bind the receipt stream to this exact permission, even when two policies have identical bytes.
    // This detects configuration mix-ups. Authentication still relies on both SSH keys.
    internal static byte[] BoundHash(string id, ReadOnlySpan<byte> policyHash)
    {
        if (id.Length != 32 || !Guid.TryParseExact(id, "N", out _) || policyHash.Length != 32)
        {
            throw new InvalidDataException();
        }
        Span<byte> data = stackalloc byte[Magic.Length + 64];
        Magic.CopyTo(data);
        Encoding.ASCII.GetBytes(id, data[Magic.Length..]);
        policyHash.CopyTo(data[^32..]);
        return SHA256.HashData(data);
    }
}
