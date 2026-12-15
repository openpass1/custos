using System.Runtime.InteropServices;

namespace Custos.Helper;

/// <summary>A stalled receiver must not hold an LVM snapshot indefinitely. A blocking pipe write
/// through Console.OpenStandardOutput may outlive cancellation even when using WriteAsync.</summary>
internal sealed partial class PipeOutput : IDisposable
{
    private const int StandardOutput = 1;
    private const int GetFlags = 3;
    private const int SetFlags = 4;
    private const int NonBlocking = 0x800;
    private const short Writable = 4;
    private readonly int _flags;

    public PipeOutput()
    {
        _flags = Fcntl(StandardOutput, GetFlags, 0);
        if (_flags < 0 || Fcntl(StandardOutput, SetFlags, _flags | NonBlocking) != 0)
        {
            throw new IOException("Cannot configure the output pipe.");
        }
    }

    public unsafe void Send(ReadOnlySpan<byte> data, CancellationToken token)
    {
        while (!data.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            nint count;
            fixed (byte* pointer = data)
            {
                count = Write(StandardOutput, pointer, (nuint)data.Length);
            }
            if (count > 0)
            {
                data = data[(int)count..];
                continue;
            }

            int error = Marshal.GetLastPInvokeError();
            if (count == 0 || error is not (4 or 11)) // EINTR, EAGAIN
            {
                throw new IOException("The receiver closed the pipe.");
            }
            if (error == 11)
            {
                var descriptor = new PollDescriptor { Fd = StandardOutput, Events = Writable };
                int ready = Poll(ref descriptor, 1, 100);
                if (ready < 0 && Marshal.GetLastPInvokeError() != 4
                    || ready > 0 && descriptor.Returned != Writable)
                {
                    throw new IOException("Cannot wait for the output pipe.");
                }
            }
        }
    }

    public void Dispose() => _ = Fcntl(StandardOutput, SetFlags, _flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        internal int Fd;
        internal short Events;
        internal short Returned;
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(ref PollDescriptor descriptor, nuint count, int timeout);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int fd, int operation, int flags);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint Write(int fd, byte* data, nuint count);
}
