using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Custos.Core.Databases;

namespace Custos.Core.Remote;

// One ordered, receiver-approved list. No server-provided name, path, command or connection
// string is used to construct either a request or a file in the set. SQL is opaque data.
internal sealed class SnapshotDatabaseClient(HelperClient helper, SnapshotGrant grant) : IDbClient
{
    private readonly Stopwatch _elapsed = new();
    private DateTimeOffset _started;
    private int _next;
    private bool _failed;

    internal long Bytes { get; private set; }
    internal TimeSpan Remaining => grant.Timeout - _elapsed.Elapsed;
    internal string? Window { get; private set; }

    internal static string Interval(DateTimeOffset start) =>
        start.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) + "/" +
        DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    public DbServerInfo Inspect(CancellationToken cancellationToken) => throw new DbException(Messages.SnapshotDatabaseFailed);

    public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_failed || _next >= grant.DatabaseIds.Length || database != grant.Scope!.Databases[_next])
        {
            throw new DbException(Messages.SnapshotDatabaseFailed);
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
            throw new DbException(Messages.SnapshotDatabaseFailed);
        }
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(remaining);
        try
        {
            byte[] pin = SnapshotWire.DatabasePin(grant.Pin, id);
            var remote = helper.Start(SnapshotWire.DatabaseCommand + id, deadline.Token);
            return new Transfer(remote, pin, grant.ByteLimit - Bytes, deadline, Completed, cancellationToken);
        }
        catch (Exception ex) when (IsTransferError(ex))
        {
            deadline.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw new DbException(Messages.SnapshotDatabaseFailed);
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

    private sealed class Transfer(RemoteStream remote, byte[] pin, long limit, CancellationTokenSource deadline,
        Action<long> completed, CancellationToken caller) : Stream, IDbDump
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _total;
        private int _remaining;
        private bool _complete;

        public Stream Output => this;
        public DbDumpExit WaitForExit() => _complete ? new(0, string.Empty) : new(-1, Messages.SnapshotDatabaseFailed);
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
                    var magic = header[..SnapshotWire.DatabaseMagic.Length];
                    remote.ReadExactly(magic);
                    if (!magic.SequenceEqual(SnapshotWire.DatabaseMagic))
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
                            || remote.ReadByte() != -1 || remote.WaitForExit() is not { Code: 0, Errors.Length: 0 })
                        {
                            throw new InvalidDataException();
                        }
                        deadline.Token.ThrowIfCancellationRequested();
                        completed(_total);
                        _complete = true;
                        return 0;
                    }
                    if (_remaining is < 0 or > SnapshotWire.BlockLimit || _remaining > limit - _total)
                    {
                        throw new InvalidDataException();
                    }
                }
                int read = remote.Read(buffer[..Math.Min(buffer.Length, _remaining)]);
                if (read == 0)
                {
                    throw new EndOfStreamException();
                }
                _hash.AppendData(buffer[..read]);
                _remaining -= read;
                _total += read;
                return read;
            }
            catch (Exception ex) when (IsTransferError(ex))
            {
                caller.ThrowIfCancellationRequested();
                throw new IOException(Messages.SnapshotDatabaseFailed);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
                remote.Dispose();
                deadline.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
