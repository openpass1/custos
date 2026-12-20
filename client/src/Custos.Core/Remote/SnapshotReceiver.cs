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
        private readonly Selection _selection;
        private readonly ITarSink? _sink;
        private IsolatedTarParser? _parser;
        internal string? Digest { get; private set; }
        private readonly IncrementalHash _hash;
        private long _total;
        private int _remaining;
        private bool _ended;

        internal Reader(RemoteStream remote, string relativeRoot, ReadOnlySpan<byte> policyHash,
            long byteLimit, ITarSink? sink, CancellationToken token)
            : this(remote, [relativeRoot], [], policyHash, byteLimit, sink, token) { }

        internal Reader(RemoteStream remote, string[] relativeRoots, string[] relativeExcludes, ReadOnlySpan<byte> policyHash,
            long byteLimit, ITarSink? sink, CancellationToken token, string[]? relativeSqliteFiles = null, string mount = "/")
        {
            if (policyHash.Length != 32 || byteLimit <= 0)
            {
                throw new InvalidDataException(Messages.RemoteSourceInvalid);
            }

            _remote = remote;
            _pin = policyHash.ToArray();
            _limit = byteLimit;
            _token = token;
            _selection = new Selection(relativeRoots, relativeExcludes, relativeSqliteFiles: relativeSqliteFiles, mount: mount);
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
            _parser ??= new IsolatedTarParser(_sink, _selection, _token);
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

    // Both live reception and replay use the same local selection. The worker receives only
    // tar bytes. In particular a compromised worker cannot supply or change the allowed roots.
    internal sealed class Selection
    {
        private readonly byte[][] _excludes;
        private readonly byte[][] _literalExcludes;
        internal IReadOnlyList<string> Roots { get; }
        internal IReadOnlyList<string> SqliteParents { get; }

        internal Selection(string[] relativeRoots, string[] relativeExcludes, bool extended = false,
            string[]? relativeSqliteFiles = null, string mount = "/")
        {
            if (relativeRoots is not { Length: >= 1 and <= 16 } || relativeExcludes is not { Length: <= 64 }
                || relativeSqliteFiles is { Length: > 64 } || relativeSqliteFiles?.Any(Invalid) == true
                || string.IsNullOrEmpty(mount) || mount[0] != '/' || mount != "/" && Invalid(mount[1..])
                || relativeRoots.Any(Invalid) || relativeExcludes.Any(Invalid))
            {
                throw new InvalidDataException(Messages.RemoteSourceInvalid);
            }

            Roots = [.. relativeRoots];
            relativeExcludes = [.. relativeExcludes];
            string[] databases = [.. relativeSqliteFiles ?? []];
            string prefix = mount == "/" ? "/" : mount + "/";
            if (extended || Roots.Count > 1 || relativeExcludes.Length > 0 || databases.Length > 0)
            {
                var scope = new SnapshotScope([.. Roots.Select(r => prefix + r)], [.. relativeExcludes.Select(e => prefix + e)],
                    databases.Length > 0 ? "sqlite" : "", 0, [.. databases.Select(f => prefix + f)]);
                // This is the file part only. SQL can be the sole reason for the extended grant.
                scope.ValidateContents(scope.Roots[0]);
            }
            // Even older single-root permissions for /var or /var/tmp must not expose
            // a different connection's private SQLite work directory.
            var reserved = new List<string>(SnapshotScope.SqliteExclusions(databases));
            foreach (string root in Roots)
            {
                string absolute = prefix + root;
                if (SnapshotScope.IsSqliteWork(absolute))
                {
                    throw new InvalidDataException(Messages.RemoteSourceInvalid);
                }
                if (SnapshotScope.SqliteWork.StartsWith(absolute + "/", StringComparison.OrdinalIgnoreCase))
                {
                    reserved.Add(root + SnapshotScope.SqliteWork[absolute.Length..]);
                }
            }
            _excludes = [.. relativeExcludes.Select(Encoding.UTF8.GetBytes)];
            _literalExcludes = [.. reserved.Select(Encoding.UTF8.GetBytes)];
            SqliteParents = [.. databases.Select(file => file[..file.LastIndexOf('/')]).Distinct(StringComparer.Ordinal)];

            static bool Invalid(string path) => string.IsNullOrEmpty(path) || path.Length > ParserWire.MaxName
                || Encoding.UTF8.GetByteCount(path) > ParserWire.MaxName || path.Any(char.IsControl)
                || path.Split('/').Any(s => s is "" or "." or "..");
        }

        // GNU tar runs with LC_ALL=C. Match the bytes of a name even if it is not valid UTF-8.
        internal bool Excluded(ReadOnlySpan<byte> path)
        {
            // These are literal paths, not user masks. A directory cannot stand in for
            // the database and introduce descendants under its name or a sidecar name.
            foreach (byte[] file in _literalExcludes)
            {
                if (path.StartsWith(file) && (path.Length == file.Length || path[file.Length] == '/'))
                {
                    return true;
                }
            }
            foreach (byte[] mask in _excludes)
            {
                if (SnapshotScope.Matches(path, mask))
                {
                    return true;
                }
            }
            return false;
        }
    }

    internal sealed class Inventory(Selection selection, ITarSink? sink) : ITarSink
    {
        // GNU tar emits each directory before its children. No ambiguity about duplicate
        // names, traversal through a link or a sibling outside the approved roots.
        private readonly Dictionary<string, bool> _entries = new(StringComparer.Ordinal);
        private readonly HashSet<string> _missing = new(selection.Roots, StringComparer.Ordinal);
        private readonly HashSet<string> _parents = new(selection.SqliteParents, StringComparer.Ordinal);
        // Bound both the dictionary and the sum of its keys, independently of the payload budget.
        private int _remainingNameBytes = 32 * 1024 * 1024;
        private int _remainingMetadataBytes = 32 * 1024 * 1024;
        internal const int MaxMembers = 250_000;

        public bool HasAllRoots => _missing.Count == 0 && _parents.Count == 0;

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
            string key = RemotePath.Key(path);
            bool root = _missing.Remove(key);
            bool databaseParent = _parents.Remove(key);
            if (selection.Excluded(path) || (root || databaseParent) && !member.IsFolder || !root && _entries.Count == 0)
            {
                throw new InvalidDataException(Messages.RemoteSourceMismatch);
            }
            if (!root)
            {
                int slash = path.LastIndexOf((byte)'/');
                if (slash < 1 || path[(slash + 1)..].SequenceEqual("."u8) || path[(slash + 1)..].SequenceEqual(".."u8)
                    || !_entries.GetValueOrDefault(RemotePath.Key(path[..slash])))
                {
                    throw new InvalidDataException(Messages.RemoteFilesMismatch);
                }
            }

            _remainingNameBytes -= path.Length;
            if (!_entries.TryAdd(key, member.IsFolder))
            {
                throw new InvalidDataException(Messages.RemoteFilesMismatch);
            }
            sink?.MemberStart(member, header);
        }

        public void MemberData(ReadOnlySpan<byte> data) => sink?.MemberData(data);

        public void MemberEnd() => sink?.MemberEnd();
    }
}
