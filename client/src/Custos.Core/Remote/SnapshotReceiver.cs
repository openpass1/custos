using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Custos.Core.Remote;

/// <summary>Full single-volume transfers. A caller may publish only after Read returns zero.
/// No extraction, extra channel, remote path to write to, or copy of the tar in a local spool.</summary>
internal static class SnapshotReceiver
{
    internal static void Receive(HelperClient helper, string relativeRoot, ReadOnlySpan<byte> policyHash,
        Stream staging, long byteLimit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(staging);
        using var remote = helper.Start(SnapshotWire.Command, token);
        using var reader = new Reader(remote, relativeRoot, policyHash, byteLimit, null, token);
        byte[] buffer = new byte[SnapshotWire.BlockLimit];
        int read;
        while ((read = reader.Read(buffer)) > 0)
        {
            staging.Write(buffer.AsSpan(0, read));
        }
    }

    internal sealed class Reader : IDisposable
    {
        private readonly RemoteStream _remote;
        private readonly byte[] _pin;
        private readonly long _limit;
        private readonly CancellationToken _token;
        private readonly string _root;
        private readonly ITarSink? _sink;
        private IsolatedTarParser? _parser;
        internal string? Digest { get; private set; }
        private readonly IncrementalHash _hash;
        private long _total;
        private int _remaining;
        private bool _ended;

        internal Reader(RemoteStream remote, string relativeRoot, ReadOnlySpan<byte> policyHash,
            long byteLimit, ITarSink? sink, CancellationToken token)
        {
            if (policyHash.Length != 32 || byteLimit <= 0 || string.IsNullOrEmpty(relativeRoot) || relativeRoot.Length > 4096
                || relativeRoot.Any(char.IsControl) || relativeRoot.Split('/').Any(s => s is "" or "." or ".."))
            {
                throw new InvalidDataException(Messages.RemoteSourceInvalid);
            }

            _remote = remote;
            _pin = policyHash.ToArray();
            _limit = byteLimit;
            _token = token;
            _root = relativeRoot;
            _sink = sink;
            _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        }

        internal int Read(Span<byte> buffer)
        {
            if (_ended || buffer.IsEmpty)
            {
                return 0;
            }
            _token.ThrowIfCancellationRequested();
            Span<byte> header = stackalloc byte[40];
            if (_total == 0)
            {
                ReadWire(header[..SnapshotWire.Magic.Length]);
                if (!header[..SnapshotWire.Magic.Length].SequenceEqual(SnapshotWire.Magic))
                {
                    throw new InvalidDataException(Messages.SnapshotRefused);
                }
                ReadWire(header[..32]);
                if (!CryptographicOperations.FixedTimeEquals(header[..32], _pin))
                {
                    throw new InvalidDataException(Messages.RemoteSourceMismatch);
                }
            }

            if (_remaining == 0)
            {
                ReadWire(header[..sizeof(int)]);
                _remaining = BinaryPrimitives.ReadInt32BigEndian(header);
                if (_remaining == 0)
                {
                    // Read the terminal evidence before finishing the parser so a failed Helper
                    // can report the actual cause even after part of a tar has been sent.
                    ReadWire(header);
                    if (_remote.ReadByte() != -1)
                    {
                        throw new InvalidDataException(Messages.SnapshotInvalid);
                    }
                    CheckExit();
                    if (_parser is null)
                    {
                        throw new InvalidDataException(Messages.SnapshotInvalid);
                    }
                    _parser.Complete();
                    byte[] digest = _hash.GetHashAndReset();
                    if (_total % TarParser.BlockSize != 0
                        || BinaryPrimitives.ReadInt64BigEndian(header) != _total
                        || !CryptographicOperations.FixedTimeEquals(header[8..], digest))
                    {
                        throw new InvalidDataException(Messages.SnapshotInvalid);
                    }
                    Digest = Convert.ToHexString(digest);
                    _ended = true;
                    return 0;
                }
                if (_remaining < 0 || _remaining > SnapshotWire.BlockLimit)
                {
                    throw new InvalidDataException(Messages.SnapshotInvalid);
                }
                if (_remaining > _limit - _total)
                {
                    throw new InvalidDataException(Messages.SnapshotLimit);
                }
            }

            int count = Math.Min(buffer.Length, _remaining);
            var data = buffer[..count];
            ReadWire(data);
            _parser ??= new IsolatedTarParser(_sink, _root, _token);
            _parser.Write(data);
            _hash.AppendData(data);
            _remaining -= count;
            _total += count;
            return count;
        }

        private void ReadWire(Span<byte> buffer)
        {
            try
            {
                _remote.ReadExactly(buffer);
            }
            catch (EndOfStreamException)
            {
                // SSH exit-status travels independently of stdout. Never wait here when a full
                // frame was rejected locally: an untrusted sender could keep the pipe open.
                CheckExit();
                throw;
            }
            _token.ThrowIfCancellationRequested();
        }

        private void CheckExit()
        {
            _token.ThrowIfCancellationRequested();
            var exit = _remote.WaitForExit();
            _token.ThrowIfCancellationRequested();
            SnapshotFailure.CheckExit(exit);
        }

        public void Dispose()
        {
            _parser?.Dispose();
            _hash.Dispose();
        }
    }

    internal sealed class Inventory(byte[] root, ITarSink? sink) : ITarSink
    {
        // GNU tar emits each directory before its children. No ambiguity about duplicate
        // names, traversal through a link or a top-level sibling of the approved root.
        private readonly Dictionary<string, bool> _entries = new(StringComparer.Ordinal);
        // Bound both the dictionary and the sum of its keys, independently of the payload budget.
        private int _remainingNameBytes = 32 * 1024 * 1024;
        private int _remainingMetadataBytes = 32 * 1024 * 1024;
        internal const int MaxMembers = 250_000;

        public bool HasRoot { get; private set; }

        public void MemberStart(TarMember member, ReadOnlySpan<byte> header)
        {
            ReadOnlySpan<byte> path = member.Name;
            if (path.Length is 0 or > 4096 || path.Length > _remainingNameBytes || path.Contains((byte)0) || _entries.Count >= MaxMembers
                || member.GnuSparseName is not null || member.Type is not ('0' or '\0' or '5' or '2'))
            {
                throw new InvalidDataException(Messages.RemoteFilesMismatch);
            }

            _remainingMetadataBytes -= member.Link.Length + Encoding.UTF8.GetByteCount(member.User) + Encoding.UTF8.GetByteCount(member.Group);
            if (_remainingMetadataBytes < 0 || path[^1] == (byte)'/' || path.IndexOf("//"u8) >= 0)
            {
                throw new InvalidDataException(Messages.SnapshotLimit);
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
            sink?.MemberStart(member, header);
        }

        public void MemberData(ReadOnlySpan<byte> data) => sink?.MemberData(data);

        public void MemberEnd() => sink?.MemberEnd();
    }
}
