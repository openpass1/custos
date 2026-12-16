using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Core.Remote;

// One ordered, receiver-approved list. No server-provided name, path, command or connection
// string is used to construct either a request or a file in the set. SQL is opaque data.
internal sealed class SnapshotDatabaseClient(HelperClient helper, SnapshotGrant grant) : IDbClient, IDisposable
{
    internal const long MaxSqliteBytes = SnapshotScope.MaxSqliteBytes;
    private readonly Stopwatch _elapsed = new();
    private DateTimeOffset _started;
    private int _next;
    private bool _failed;
    // SQLite frames and the tar are sections of ONE bounded SSH command. Do not start a
    // second snapshot, even after the last database. Ownership passes to the tar reader.
    private (RemoteStream Stream, CancellationTokenSource Deadline)? _snapshot;
    internal bool Sqlite => grant.Scope?.Engine == DbEngines.Sqlite;
    internal DateTimeOffset Started => _started;
    internal SnapshotFailure? Failure { get; private set; }
    internal string Error => Failure?.Message ?? (Sqlite ? Messages.SnapshotSqliteFailed : Messages.SnapshotDatabaseFailed);

    internal static string SetPath(string engine, string name, HashSet<string> used)
    {
        if (engine != DbEngines.Sqlite)
        {
            return $"{DbTools.SetFolder}/{engine}/{DbTools.FileName(name, used)}.sql";
        }
        // Never allow a source path or host-dependent path separator into an output path.
        // The numeric prefix eliminates collisions with reserved device names on Windows.
        string basename = name[(name.LastIndexOf('/') + 1)..];
        int dot = basename.LastIndexOf('.');
        if (dot > 0 && basename[dot..].ToLowerInvariant() is ".db" or ".sqlite" or ".sqlite3")
        {
            basename = basename[..dot];
        }
        string ordinal = used.Count.ToString("D2", CultureInfo.InvariantCulture);
        return $"{DbTools.SetFolder}/sqlite/{ordinal}-{DbTools.FileName(basename, used)}.sqlite";
    }

    // Only check the static file envelope here. An SSH source can supply arbitrary bytes.
    // In particular, never open the received database or execute its schema on the receiver.
    internal static bool ValidSqlite(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 100 || !header.StartsWith("SQLite format 3\0"u8)
            || header[18] != 1 || header[19] != 1 || !header.Slice(21, 3).SequenceEqual(new byte[] { 64, 32, 32 }))
        {
            return false;
        }
        int page = BinaryPrimitives.ReadUInt16BigEndian(header[16..]);
        if (page == 1)
        {
            page = 65536;
        }
        uint pages = BinaryPrimitives.ReadUInt32BigEndian(header[28..]);
        return page >= 512 && (page & (page - 1)) == 0 && pages > 0 && (long)page * pages == length
            && length <= MaxSqliteBytes && header.Slice(24, 4).SequenceEqual(header.Slice(92, 4));
    }

    internal (RemoteStream Stream, CancellationTokenSource Deadline) TakeSnapshot()
    {
        if (!Sqlite || _snapshot is not { } pair || _failed || _next != grant.DatabaseIds.Length)
        {
            throw new InvalidDataException(Messages.SnapshotUnconfirmed);
        }
        _snapshot = null;
        return pair;
    }

    public void Dispose()
    {
        if (_snapshot is { } pair)
        {
            _snapshot = null;
            pair.Stream.Dispose();
            pair.Deadline.Dispose();
        }
    }

    internal long Bytes { get; private set; }
    internal TimeSpan Remaining => grant.Timeout - _elapsed.Elapsed;
    internal string? Window { get; private set; }

    internal static string Interval(DateTimeOffset start) =>
        start.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) + "/" +
        DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    public DbServerInfo Inspect(CancellationToken cancellationToken) => throw new DbException(Error);

    public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_failed || _next >= grant.DatabaseIds.Length || database != grant.Scope!.Databases[_next])
        {
            throw new DbException(Error);
        }
        // Only a fully verified receipt can unlock the next operation, including the file snapshot.
        _failed = true;
        if (_next == 0)
        {
            _started = DateTimeOffset.UtcNow;
            _elapsed.Start();
        }
        string id = grant.DatabaseIds[_next];
        var remaining = Remaining;
        if (remaining <= TimeSpan.Zero || Bytes >= grant.ByteLimit)
        {
            if (Sqlite)
            {
                Failure = new SnapshotFailure(remaining <= TimeSpan.Zero ? Messages.SnapshotDeadline : Messages.SnapshotLimit);
            }
            throw new DbException(Error);
        }
        var deadline = _snapshot?.Deadline ?? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            if (_snapshot is null)
            {
                deadline.CancelAfter(remaining);
            }
            deadline.Token.ThrowIfCancellationRequested();
            byte[] pin = Sqlite ? SnapshotWire.SqlitePin(grant.Pin, id) : SnapshotWire.DatabasePin(grant.Pin, id);
            var remote = _snapshot?.Stream ?? helper.Start(Sqlite ? SnapshotWire.Command : SnapshotWire.DatabaseCommand + id, deadline.Token);
            if (Sqlite)
            {
                _snapshot = (remote, deadline);
            }
            return new Transfer(this, remote, pin, grant.ByteLimit - Bytes, deadline, cancellationToken);
        }
        catch (Exception ex) when (IsTransferError(ex))
        {
            if (Sqlite && deadline.IsCancellationRequested)
            {
                Failure = new SnapshotFailure(Messages.SnapshotDeadline);
            }
            if (_snapshot is null)
            {
                deadline.Dispose();
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw new DbException(Error);
        }
    }

    private void Completed(long bytes)
    {
        Bytes += bytes;
        _failed = false;
        if (++_next == grant.DatabaseIds.Length)
        {
            Window = Interval(_started);
        }
    }

    private static bool IsTransferError(Exception ex) =>
        ex is IOException or InvalidDataException or SshFailedException or OperationCanceledException or TimeoutException;

    private sealed class Transfer(SnapshotDatabaseClient owner, RemoteStream remote, byte[] pin, long limit,
        CancellationTokenSource deadline, CancellationToken caller) : Stream, IDbDump
    {
        private readonly byte[]? _sqliteHeader = owner.Sqlite ? new byte[100] : null;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _total;
        private int _remaining;
        private bool _complete;

        public Stream Output => this;
        public DbDumpExit WaitForExit() => _complete ? new(0, string.Empty) : new(-1, owner.Error);
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_complete || buffer.IsEmpty)
            {
                return 0;
            }
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                Span<byte> header = stackalloc byte[40];
                if (_total == 0)
                {
                    var expected = owner.Sqlite ? SnapshotWire.SqliteMagic : SnapshotWire.DatabaseMagic;
                    var magic = header[..expected.Length];
                    remote.ReadExactly(magic);
                    if (!magic.SequenceEqual(expected))
                    {
                        throw new InvalidDataException();
                    }
                    remote.ReadExactly(header[..32]);
                    if (!CryptographicOperations.FixedTimeEquals(header[..32], pin))
                    {
                        throw new InvalidDataException();
                    }
                }
                if (_remaining == 0)
                {
                    remote.ReadExactly(header[..4]);
                    _remaining = BinaryPrimitives.ReadInt32BigEndian(header);
                    if (_remaining == 0)
                    {
                        remote.ReadExactly(header);
                        if (_total <= 0 || BinaryPrimitives.ReadInt64BigEndian(header) != _total
                            || !CryptographicOperations.FixedTimeEquals(header[8..], _hash.GetHashAndReset())
                            || (_sqliteHeader is not null ? !ValidSqlite(_sqliteHeader, _total)
                                : remote.ReadByte() != -1 || remote.WaitForExit() is not { Code: 0, Errors.Length: 0 }))
                        {
                            throw new InvalidDataException();
                        }
                        deadline.Token.ThrowIfCancellationRequested();
                        owner.Completed(_total);
                        _complete = true;
                        return 0;
                    }
                    if (_remaining is < 0 or > SnapshotWire.BlockLimit)
                    {
                        throw new InvalidDataException();
                    }
                    if (_remaining > limit - _total || owner.Sqlite && _remaining > MaxSqliteBytes - _total)
                    {
                        if (owner.Sqlite)
                        {
                            owner.Failure = new SnapshotFailure(Messages.SnapshotLimit);
                        }
                        throw new InvalidDataException();
                    }
                }
                int read = remote.Read(buffer[..Math.Min(buffer.Length, _remaining)]);
                if (read == 0)
                {
                    throw new EndOfStreamException();
                }
                if (_sqliteHeader is not null && _total < _sqliteHeader.Length)
                {
                    int offset = (int)_total;
                    buffer[..Math.Min(read, _sqliteHeader.Length - offset)].CopyTo(_sqliteHeader.AsSpan(offset));
                }
                _hash.AppendData(buffer[..read]);
                _remaining -= read;
                _total += read;
                return read;
            }
            catch (Exception ex) when (IsTransferError(ex))
            {
                caller.ThrowIfCancellationRequested();
                if (owner.Sqlite && ex is EndOfStreamException && !deadline.IsCancellationRequested)
                {
                    // EOF may precede the SSH exit status. Only accept mapped local diagnostics.
                    try
                    {
                        SnapshotFailure.CheckExit(remote.WaitForExit());
                    }
                    catch (SnapshotFailure failure)
                    {
                        if (failure.Status != SnapshotStatus.DatabaseFailed)
                        {
                            owner.Failure = failure;
                        }
                    }
                    catch (Exception error) when (IsTransferError(error))
                    {
                        caller.ThrowIfCancellationRequested();
                    }
                }
                caller.ThrowIfCancellationRequested();
                if (owner.Sqlite && deadline.IsCancellationRequested && owner.Failure is null)
                {
                    owner.Failure = new SnapshotFailure(Messages.SnapshotDeadline);
                }
                throw new IOException(owner.Error);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
                if (!owner.Sqlite)
                {
                    remote.Dispose();
                    deadline.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
