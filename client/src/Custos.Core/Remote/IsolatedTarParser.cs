using System.Buffers;
using System.ComponentModel;
using System.Text;

namespace Custos.Core.Remote;

/// <summary>One isolated process per archive. No keys, task configuration, paths of destinations or
/// file handles of the store cross this boundary. Only bounded metadata comes back. All bytes forwarded
/// to the consumer (including extended headers on restore) are slices of the original stream.</summary>
internal sealed class IsolatedTarParser : IDisposable
{
    private const int ReplyTimeout = 30_000;
    private readonly IParserProcess _child;
    private readonly BinaryReader _reader;
    private readonly BinaryWriter _writer;
    private readonly CancellationToken _token;
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationTokenRegistration _stop;
    private readonly SnapshotReceiver.Inventory _inventory;
    private readonly ArrayBufferWriter<byte> _headers = new();
    private long _data;
    private int _padding;
    private bool _inMember;
    private bool _completed;
    private bool _disposed;

    internal IsolatedTarParser(ITarSink? sink, string relativeRoot, CancellationToken token)
        : this(sink, relativeRoot, ParserProcess.Start, token) { }

    internal IsolatedTarParser(ITarSink? sink, SnapshotReceiver.Selection selection, CancellationToken token)
        : this(sink, selection, ParserProcess.Start, token) { }

    internal IsolatedTarParser(ITarSink? sink, string relativeRoot, Func<IParserProcess> start, CancellationToken token)
        : this(sink, new SnapshotReceiver.Selection([relativeRoot], []), start, token) { }

    private IsolatedTarParser(ITarSink? sink, SnapshotReceiver.Selection selection, Func<IParserProcess> start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _inventory = new SnapshotReceiver.Inventory(selection, sink);
        _token = token;
        try
        {
            _child = start();
            _deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            _stop = _deadline.Token.Register(_child.Kill);
            _deadline.CancelAfter(ReplyTimeout);
            _reader = new BinaryReader(_child.Output, Encoding.UTF8, leaveOpen: true);
            _writer = new BinaryWriter(_child.Input, Encoding.UTF8, leaveOpen: true);
            if (_reader.ReadInt32() != ParserWire.Version)
            {
                throw new InvalidDataException();
            }
            _deadline.CancelAfter(Timeout.Infinite);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException
            or PlatformNotSupportedException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            _stop.Dispose();
            _deadline?.Dispose();
            _child?.Dispose();
            token.ThrowIfCancellationRequested();
            throw new IOException(Messages.SnapshotIsolation);
        }
    }

    internal long Position { get; private set; }
    internal bool Ended { get; private set; }

    internal void Write(ReadOnlySpan<byte> data)
    {
        if (_completed)
        {
            throw Invalid();
        }
        while (!data.IsEmpty)
        {
            _token.ThrowIfCancellationRequested();
            int take = Math.Min(data.Length, ParserWire.Block);
            if (Ended)
            {
                RequireZeros(data[..take]);
            }
            else
            {
                try
                {
                    _deadline.CancelAfter(ReplyTimeout);
                    Exchange(data[..take]);
                    _deadline.CancelAfter(Timeout.Infinite);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    _token.ThrowIfCancellationRequested();
                    throw new IOException(Messages.SnapshotIsolation);
                }
            }

            Position += take;
            data = data[take..];
        }
    }

    private void Exchange(ReadOnlySpan<byte> data)
    {
        // Requests are bounded and strictly half-duplex. The worker consumes the whole
        // request before replying, so neither end can block on two full pipes.
        _writer.Write(data.Length);
        _writer.Write(data);
        _writer.Flush();
        ConsumeMember(ref data);
        while (true)
        {
            switch (_reader.ReadByte())
            {
                case ParserWire.Member:
                    int total = _reader.ReadInt32();
                    int need = total - _headers.WrittenCount;
                    if (_inMember || total is < 512 or > ParserWire.MaxHeader || total % 512 != 0
                        || need < 1 || need > data.Length)
                    {
                        throw Invalid();
                    }

                    var member = ReadMember();
                    _headers.Write(data[..need]);
                    data = data[need..];
                    _inventory.MemberStart(member, _headers.WrittenSpan);
                    _headers.ResetWrittenCount();
                    _inMember = true;
                    _data = member.Size;
                    _padding = (int)((512 - _data % 512) % 512);
                    ConsumeMember(ref data);
                    break;
                case ParserWire.More:
                    if (data.Length > ParserWire.MaxHeader - _headers.WrittenCount)
                    {
                        throw Invalid();
                    }
                    _headers.Write(data);
                    return;
                case ParserWire.Ended:
                    if (_inMember || _headers.WrittenCount + data.Length < 1024 || !_inventory.HasAllRoots)
                    {
                        throw Invalid();
                    }
                    RequireZeros(_headers.WrittenSpan);
                    RequireZeros(data);
                    Ended = true;
                    return;
                default:
                    throw Invalid();
            }
        }
    }

    private void ConsumeMember(ref ReadOnlySpan<byte> data)
    {
        if (!_inMember)
        {
            return;
        }

        int take = (int)Math.Min(_data, data.Length);
        if (take > 0)
        {
            _inventory.MemberData(data[..take]);
            _data -= take;
            data = data[take..];
        }
        int padding = Math.Min(data.Length, _padding);
        RequireZeros(data[..padding]);
        _padding -= padding;
        data = data[padding..];
        if (_data == 0 && _padding == 0)
        {
            _inventory.MemberEnd();
            _inMember = false;
        }
    }

    private TarMember ReadMember()
    {
        char type = (char)_reader.ReadByte();
        long size = _reader.ReadInt64();
        long mtime = _reader.ReadInt64();
        long uid = _reader.ReadInt64();
        long gid = _reader.ReadInt64();
        int mode = _reader.ReadInt32();
        if (type is not ('0' or '\0' or '5' or '2') || size < 0 || (type is '5' or '2' && size != 0)
            || uid < 0 || gid < 0 || mode is < 0 or > 4095)
        {
            throw Invalid();
        }
        byte[] name = Field(ParserWire.MaxName);
        byte[] link = Field(ParserWire.MaxName);
        if ((type == '2') != (link.Length > 0))
        {
            throw Invalid();
        }
        return new TarMember
        {
            Type = type, Size = size, MTimeTicks = mtime, Uid = uid, Gid = gid,
            Mode = Convert.ToString(mode, 8), Name = name, Link = link,
            User = Encoding.UTF8.GetString(Field(ParserWire.MaxOwner)),
            Group = Encoding.UTF8.GetString(Field(ParserWire.MaxOwner)),
        };
    }

    private byte[] Field(int maximum)
    {
        int length = _reader.ReadInt32();
        if ((uint)length > maximum)
        {
            throw Invalid();
        }
        byte[] bytes = _reader.ReadBytes(length);
        if (bytes.Length != length || bytes.AsSpan().Contains((byte)0))
        {
            throw Invalid();
        }

        return bytes;
    }

    private static void RequireZeros(ReadOnlySpan<byte> data)
    {
        if (data.IndexOfAnyExcept((byte)0) >= 0)
        {
            throw Invalid();
        }
    }

    internal void Complete()
    {
        _token.ThrowIfCancellationRequested();
        if (!Ended || Position % 512 != 0 || _completed)
        {
            throw Invalid();
        }
        try
        {
            _deadline.CancelAfter(ReplyTimeout);
            _writer.Write(0);
            _writer.Flush();
            if (_reader.ReadByte() != ParserWire.Done || _reader.BaseStream.ReadByte() != -1
                || !_child.WaitForExit(ReplyTimeout) || _child.ExitCode != 0 || _deadline.IsCancellationRequested)
            {
                throw new IOException(Messages.SnapshotIsolation);
            }
            _deadline.CancelAfter(Timeout.Infinite);
            _completed = true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _token.ThrowIfCancellationRequested();
            throw new IOException(Messages.SnapshotIsolation);
        }
    }

    private static InvalidDataException Invalid() => new(Messages.SnapshotInvalid);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _stop.Dispose();
        _deadline.Dispose();
        _reader.Dispose();
        try
        {
            _writer.Dispose();
        }
        catch (IOException)
        {
            // BinaryWriter flushes even with leaveOpen. A dead worker has already
            // failed the exchange. Do not mask cancellation or leak the process.
        }
        finally
        {
            _child.Dispose();
        }
    }
}
