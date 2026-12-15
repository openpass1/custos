using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Custos.Core.Remote;

/// <summary>Receiver for the full single-volume pilot. The caller supplies its own unpublished
/// output and policy pin. Only a successful return permits publication. Never unpack remote paths.</summary>
internal static class SnapshotReceiver
{
    internal static void Receive(HelperClient helper, string relativeRoot, ReadOnlySpan<byte> policyHash,
        Stream staging, long byteLimit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(helper);
        ArgumentNullException.ThrowIfNull(staging);
        if (policyHash.Length != 32 || byteLimit <= 0 || string.IsNullOrEmpty(relativeRoot) || relativeRoot.Length > 4096
            || relativeRoot.Any(char.IsControl) || relativeRoot.Split('/').Any(s => s is "" or "." or ".."))
        {
            throw new InvalidDataException(Messages.RemoteSourceInvalid);
        }

        token.ThrowIfCancellationRequested();
        using var remote = helper.Start(SnapshotWire.Command, token);
        var buffer = new byte[SnapshotWire.BlockLimit];
        remote.ReadExactly(buffer.AsSpan(0, SnapshotWire.Magic.Length));
        if (!buffer.AsSpan(0, SnapshotWire.Magic.Length).SequenceEqual(SnapshotWire.Magic))
        {
            throw new InvalidDataException(Messages.RemoteSourceInvalid);
        }
        remote.ReadExactly(buffer.AsSpan(0, 32));
        if (!CryptographicOperations.FixedTimeEquals(buffer.AsSpan(0, 32), policyHash))
        {
            throw new InvalidDataException(Messages.RemoteSourceMismatch);
        }

        var inventory = new Inventory(Encoding.UTF8.GetBytes(relativeRoot));
        var parser = new TarParser(inventory);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            remote.ReadExactly(buffer.AsSpan(0, sizeof(int)));
            int count = BinaryPrimitives.ReadInt32BigEndian(buffer);
            if (count == 0)
            {
                break;
            }
            if (count < 0 || count > buffer.Length || count > byteLimit - total)
            {
                throw new InvalidDataException(Messages.RemoteFilesMismatch);
            }

            var data = buffer.AsSpan(0, count);
            remote.ReadExactly(data);
            parser.Write(data);
            hash.AppendData(data);
            staging.Write(data);
            total += count;
        }

        parser.Complete();
        remote.ReadExactly(buffer.AsSpan(0, 40));
        if (!inventory.HasRoot || total % TarParser.BlockSize != 0 || BinaryPrimitives.ReadInt64BigEndian(buffer) != total
            || !CryptographicOperations.FixedTimeEquals(buffer.AsSpan(8, 32), hash.GetHashAndReset()) || remote.ReadByte() != -1)
        {
            throw new InvalidDataException(Messages.RemoteFilesMismatch);
        }
        var exit = remote.WaitForExit();
        token.ThrowIfCancellationRequested();
        if (exit.Code != 0 || !string.IsNullOrEmpty(exit.Errors))
        {
            throw new InvalidDataException(Messages.RemoteFilesMismatch);
        }
    }

    private sealed class Inventory(byte[] root) : ITarSink
    {
        // GNU tar emits each directory before its children. No ambiguity about duplicate
        // names, traversal through a link or a top-level sibling of the approved root.
        private readonly Dictionary<string, bool> _entries = new(StringComparer.Ordinal);
        // Bound both the dictionary and the sum of its keys, independently of the payload budget.
        private int _remainingNameBytes = 32 * 1024 * 1024;
        private const int MaxMembers = 250_000;

        public bool HasRoot { get; private set; }

        public void MemberStart(TarMember member, ReadOnlySpan<byte> header)
        {
            ReadOnlySpan<byte> path = member.Name;
            if (path.Length is 0 or > 4096 || path.Length > _remainingNameBytes || path.Contains((byte)0) || _entries.Count >= MaxMembers
                || member.GnuSparseName is not null || member.Type is not ('0' or '\0' or '5' or '2'))
            {
                throw new InvalidDataException(Messages.RemoteFilesMismatch);
            }

            if (!HasRoot)
            {
                if (!member.IsFolder || !path.SequenceEqual(root))
                {
                    throw new InvalidDataException(Messages.RemoteSourceMismatch);
                }
                HasRoot = true;
            }
            else
            {
                int slash = path.LastIndexOf((byte)'/');
                if (slash < 1 || path[(slash + 1)..].SequenceEqual("."u8) || path[(slash + 1)..].SequenceEqual(".."u8)
                    || !_entries.GetValueOrDefault(RemotePath.Key(path[..slash])))
                {
                    throw new InvalidDataException(Messages.RemoteFilesMismatch);
                }
            }

            _remainingNameBytes -= path.Length;
            if (!_entries.TryAdd(RemotePath.Key(path), member.IsFolder))
            {
                throw new InvalidDataException(Messages.RemoteFilesMismatch);
            }
        }

        public void MemberData(ReadOnlySpan<byte> data) { }

        public void MemberEnd() { }
    }
}
