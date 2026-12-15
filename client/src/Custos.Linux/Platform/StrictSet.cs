using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Linux.Analysis;
using Custos.Linux.Profiles;

namespace Custos.Service.Platform;

internal sealed record StrictMetadata(string Kind, string TaskId, string PlanId, string RunId, DateTimeOffset CapturedAt,
    string OriginUuid, string FileSystem, string[] Roots, string[] Components)
{
    // Keep v1 manifests byte-compatible. New profiles explicitly bind their capture operation.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Capture { get; init; }
}

internal sealed record StrictManifest(int SchemaVersion, string ArchiveSha256, long ArchiveBytes, long Entries, StrictMetadata Metadata);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(StrictManifest))]
internal sealed partial class StrictJson : JsonSerializerContext;

/// <summary>One snapshot archive, a private manifest and a digest kept independently by the agent.</summary>
internal static class StrictSet
{
    internal const string ArchiveName = "capture.tar.gz";
    internal const string ManifestName = "strict.json";
    internal static readonly string[] Files = [ArchiveName, ManifestName];
    private const int ManifestLimit = 1024 * 1024;

    // Only installed profiles may run. Verification of existing receipts must also work
    // when the original profile has been retired or superseded.
    internal static bool Supports(ApplicationReference? reference) =>
        ApplicationPolicy.IsStrict(reference) && ProfileCatalog.IsStrict(reference?.Kind);

    internal static string Seal(string directory, StrictMetadata metadata, CancellationToken token) =>
        Seal(directory, metadata, token, out _);

    // Called only for a newly captured archive, before the containing directory is published.
    internal static string Seal(string directory, StrictMetadata metadata, CancellationToken token, out long entries)
    {
        token.ThrowIfCancellationRequested();
        if (!Valid(metadata))
        {
            throw new InvalidDataException("Invalid strict capture metadata.");
        }

        using var archive = MonitorRestoreFiles.OpenSource(directory, Path.Combine(directory, ArchiveName));
        long length = archive.Length;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var compressed = new ArchiveStream(archive, hash, token);
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress, leaveOpen: true);
        (long Entries, uint Crc, uint Size) inspected;
        try
        {
            inspected = Inspect(gzip, metadata.Roots, token);
        }
        catch (Exception ex) when (ex is OverflowException or FormatException)
        {
            throw new InvalidDataException("Invalid numeric field in strict tar.", ex);
        }
        entries = inspected.Entries;
        // GZipStream alone can accept EOF partway through the trailer. The writer emits exactly one gzip member.
        if (compressed.Position != length || archive.Length != length
            || BinaryPrimitives.ReadUInt32LittleEndian(compressed.Trailer) != inspected.Crc
            || BinaryPrimitives.ReadUInt32LittleEndian(compressed.Trailer.AsSpan(4)) != inspected.Size)
        {
            throw new InvalidDataException("Invalid strict gzip trailer.");
        }

        var manifest = new StrictManifest(1, Convert.ToHexString(hash.GetHashAndReset()), length, entries, metadata);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, StrictJson.Default.StrictManifest);
        if (bytes.Length > ManifestLimit)
        {
            throw new InvalidDataException("Strict manifest exceeds its size limit.");
        }
        token.ThrowIfCancellationRequested();
        using var file = new FileStream(Path.Combine(directory, ManifestName), new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        file.Write(bytes);
        file.Flush(flushToDisk: true);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>Compare the exact bytes with the original sealed archive. Never decompress untrusted input.</summary>
    internal static string Check(string directory, string taskId, ApplicationReference expected, string manifestSha256, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(directory) || !ValidId(taskId)
            || !ApplicationPolicy.IsStrict(expected)
            || !ApplicationRequest.ValidDigest(manifestSha256))
        {
            return "unknown";
        }

        try
        {
            if (Native.InspectMode(directory, out int error) is null && error == 2) // ENOENT
            {
                return "missing";
            }
            using var file = MonitorRestoreFiles.OpenSource(directory, Path.Combine(directory, ManifestName));
            long length = file.Length;
            if (length is < 1 or > ManifestLimit)
            {
                return "incomplete";
            }
            byte[] bytes = new byte[length];
            file.ReadExactly(bytes);
            if (file.ReadByte() != -1 || Convert.ToHexString(SHA256.HashData(bytes)) != manifestSha256)
            {
                return "mismatch";
            }
            var manifest = JsonSerializer.Deserialize(bytes, StrictJson.Default.StrictManifest);
            if (manifest is not { SchemaVersion: 1, Entries: > 0, ArchiveBytes: > 0 }
                || !ApplicationRequest.ValidDigest(manifest.ArchiveSha256) || !Valid(manifest.Metadata))
            {
                return "unknown";
            }
            if (manifest.Metadata.TaskId != taskId || manifest.Metadata.PlanId != expected.PlanId
                || manifest.Metadata.Kind != expected.Kind || manifest.Metadata.Capture != expected.Capture)
            {
                return "mismatch";
            }

            using var archive = MonitorRestoreFiles.OpenSource(directory, Path.Combine(directory, ArchiveName));
            if (archive.Length != manifest.ArchiveBytes)
            {
                return "incomplete";
            }
            byte[] digest = SHA256.HashDataAsync(archive, token).AsTask().GetAwaiter().GetResult();
            return archive.Position == manifest.ArchiveBytes && Convert.ToHexString(digest) == manifest.ArchiveSha256
                ? "verified" : "mismatch";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or JsonException)
        {
            return "incomplete";
        }
    }

    private static bool ValidId(string? value) => Guid.TryParse(value, out var id) && id != Guid.Empty;

    private static bool Valid(StrictMetadata? metadata)
    {
        if (metadata is not { FileSystem: "ext4" or "xfs", Roots.Length: > 0, Components.Length: > 0 }
            || !ValidId(metadata.TaskId) || !ValidId(metadata.RunId) || metadata.CapturedAt == default
            || string.IsNullOrWhiteSpace(metadata.OriginUuid) || metadata.Components.Any(string.IsNullOrWhiteSpace))
        {
            return false;
        }
        try
        {
            var reference = ApplicationPolicy.Reference(metadata.Kind, metadata.PlanId, strict: true);
            return metadata.Capture == reference.Capture && ValidRoots(metadata.Roots);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool ValidRoots(string[] roots)
    {
        var unique = roots.ToHashSet(StringComparer.Ordinal);
        return unique.Count == roots.Length && roots.All(path => Path.IsPathFullyQualified(path) && !path.EndsWith('/')
            && Path.GetFullPath(path) == path && !HasAncestor(path, unique));
    }

    private static bool HasAncestor(string path, HashSet<string> candidates)
    {
        for (string? parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
        {
            if (candidates.Contains(parent))
            {
                return true;
            }
        }
        return false;
    }

    private static bool Relative(string path) => path.Length != 0 && !path.StartsWith('/') && !path.EndsWith('/')
        && !path.Contains('\0') && Path.GetFullPath(path, "/") == "/" + path;

    private static (long Entries, uint Crc, uint Size) Inspect(Stream gzip, string[] roots, CancellationToken token)
    {
        // The shared parser uses PAX record lengths. Splitting on newlines would break ACLs and binary xattrs.
        var members = new Members(roots);
        var parser = new TarParser(members);
        var crc = new Crc32();
        byte[] buffer = new byte[128 * 1024];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read = gzip.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (read == 0)
            {
                break;
            }
            if (read % TarParser.BlockSize != 0)
            {
                throw new InvalidDataException("Incomplete strict tar record.");
            }
            crc.Append(buffer.AsSpan(0, read));
            for (int offset = 0; offset < read; offset += TarParser.BlockSize)
            {
                if (parser.Ended && buffer.AsSpan(offset, TarParser.BlockSize).ContainsAnyExcept((byte)0))
                {
                    throw new InvalidDataException("Unexpected data after strict tar.");
                }
                parser.Write(buffer.AsSpan(offset, TarParser.BlockSize));
            }
        }
        parser.Complete();
        if (!members.Complete)
        {
            throw new InvalidDataException("Strict archive is missing a root.");
        }
        return (members.Count, crc.GetCurrentHashAsUInt32(), unchecked((uint)parser.Position));
    }

    // GNU tar visits each root in depth-first order. Only open directories, never a symbolic link,
    // can be ancestors of the next entry. This avoids an index of all mail files in memory.
    private sealed class Members(string[] roots) : ITarSink
    {
        private readonly HashSet<string> _pending = roots.Select(r => r[1..]).ToHashSet(StringComparer.Ordinal);
        private readonly Stack<string> _directories = new();
        private readonly HashSet<string> _symbols = new(StringComparer.Ordinal);
        internal long Count { get; private set; }
        internal bool Complete => _pending.Count == 0;

        public void MemberStart(TarMember member, ReadOnlySpan<byte> header)
        {
            string name = Encoding.UTF8.GetString(member.GnuSparseName ?? member.Name);
            if (!Relative(name) || _symbols.Contains(name))
            {
                throw new InvalidDataException("Invalid path in strict archive.");
            }
            string? parent = Path.GetDirectoryName(name);
            while (_directories.TryPeek(out string? current) && current != parent)
            {
                _directories.Pop();
            }
            if (_directories.Count == 0 && !_pending.Remove(name))
            {
                throw new InvalidDataException("Strict archive contains an unexpected root or descendant.");
            }
            if (member.IsFolder)
            {
                _directories.Push(name);
            }
            else if (member.Type == '1')
            {
                string link = Encoding.UTF8.GetString(member.Link);
                if (!Relative(link) || HasAncestor(link, _symbols) || !roots.Any(root => SnapshotPlan.Inside("/" + link, root)))
                {
                    throw new InvalidDataException("Invalid hard link in strict archive.");
                }
            }
            else if (member.Type == '2')
            {
                _symbols.Add(name);
            }
            // A Postfix spool may include named pipes. GNU tar records the FIFO itself, never its stream.
            else if (!member.IsFile && member.Type != '6')
            {
                throw new InvalidDataException("Unexpected member type in strict archive.");
            }
            Count++;
        }

        public void MemberData(ReadOnlySpan<byte> data) { }
        public void MemberEnd() { }
    }

    private sealed class ArchiveStream(Stream source, IncrementalHash hash, CancellationToken token) : Stream
    {
        private long _position;
        internal byte[] Trailer { get; } = new byte[8];

        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            int read = source.Read(buffer);
            hash.AppendData(buffer[..read]);
            // Retain the last eight bytes of the very same stream, including when split across reads.
            int take = Math.Min(read, Trailer.Length);
            Trailer.AsSpan(take).CopyTo(Trailer);
            buffer[(read - take)..read].CopyTo(Trailer.AsSpan(Trailer.Length - take));
            _position += read;
            return read;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override long Length => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
