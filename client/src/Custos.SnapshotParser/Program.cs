using System.Text;
using Custos.Core.Remote;

namespace Custos.SnapshotParser;

internal static class Program
{
#if CUSTOS_NATIVE_WINDOWS
    // With CustomNativeMain the Native AOT bootstrapper initializes the runtime on
    // the first reverse P/Invoke. Let the x64 CRT call this exported wmain directly.
    // The regular managed entrypoint would initialize COM before the token checks.
    [System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "wmain")]
    private static unsafe int WindowsMain(int argc, char** argv)
        => argc == 1 && argv != null ? Main() : 78;
#endif

    private static int Main()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                int failure = WindowsIsolation.CheckConfinement();
                if (failure != 0)
                {
                    return failure;
                }
            }
            using var input = new BinaryReader(OperatingSystem.IsWindows() ? WindowsIsolation.OpenPipe(FileAccess.Read) : Pipe(0, FileAccess.Read));
            using var output = new BinaryWriter(new BufferedStream(OperatingSystem.IsWindows() ? WindowsIsolation.OpenPipe(FileAccess.Write) : Pipe(1, FileAccess.Write), ParserWire.Block));
            var buffer = new byte[ParserWire.Block];
            var sink = new Metadata(output);
            var parser = new TarParser(sink);
#if !CUSTOS_NATIVE_READER
            WarmUp();
#endif
            if (OperatingSystem.IsLinux())
            {
                LinuxIsolation.Enter();
            }
            else if (OperatingSystem.IsMacOS())
            {
                MacIsolation.Enter();
            }
            else if (!OperatingSystem.IsWindows())
            {
                return 78;
            }

            // Do not read even a length until OS isolation has been established.
            output.Write(ParserWire.Version);
            output.Flush();
            try
            {
                while (true)
                {
                    int length = input.ReadInt32();
                    if (length == 0)
                    {
                        parser.Complete();
                        output.Write(ParserWire.Done);
                        output.Flush();
                        return 0;
                    }
                    if (length is < 0 or > ParserWire.Block)
                    {
                        return 65;
                    }
                    var block = buffer.AsSpan(0, length);
                    input.BaseStream.ReadExactly(block);
                    parser.Write(block);
                    output.Write(parser.Ended ? ParserWire.Ended : ParserWire.More);
                    output.Flush();
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException or ArgumentException)
            {
                output.Write(ParserWire.Invalid);
                output.Flush();
                return 65;
            }
        }
#pragma warning disable CA1031 // Closed protocol. Never forward diagnostics, stack traces or names.
        catch (Exception)
#pragma warning restore CA1031
        {
            return 78;
        }
    }

    private static FileStream Pipe(int fd, FileAccess access) =>
        new(new Microsoft.Win32.SafeHandles.SafeFileHandle(fd, ownsHandle: false), access, bufferSize: 1);

#if !CUSTOS_NATIVE_READER
    private static void WarmUp()
    {
        foreach (var name in typeof(Program).Assembly.GetReferencedAssemblies())
        {
            _ = System.Reflection.Assembly.Load(name);
        }
        // Load the reader's framework dependencies before filesystem access is taken away.
        using var output = new BinaryWriter(Stream.Null);
        var parser = new TarParser(new Metadata(output));
        var header = new byte[TarParser.BlockSize];
        "item"u8.CopyTo(header);
        header[156] = (byte)'5';
        header.AsSpan(148, 8).Fill((byte)' ');
        Encoding.ASCII.GetBytes(Convert.ToString(header.Sum(b => b), 8).PadLeft(6, '0')).CopyTo(header, 148);
        parser.Write(header);
        parser.Write(new byte[TarParser.BlockSize * 2]);
        parser.Complete();
        _ = RemotePath.ParseUnixTicks("0.5"u8);
    }

#endif

    private sealed class Metadata(BinaryWriter writer) : ITarSink
    {
        public void MemberStart(TarMember member, ReadOnlySpan<byte> header)
        {
            if (member.Type is not ('0' or '\0' or '5' or '2') || member.GnuSparseName is not null
                || header.Length > ParserWire.MaxHeader)
            {
                throw new InvalidDataException();
            }
            writer.Write(ParserWire.Member);
            writer.Write(header.Length);
            writer.Write((byte)member.Type);
            writer.Write(member.Size);
            writer.Write(member.MTimeTicks);
            writer.Write(member.Uid);
            writer.Write(member.Gid);
            writer.Write(Convert.ToInt32(member.Mode, 8));
            Field(member.Name, ParserWire.MaxName);
            Field(member.Link, ParserWire.MaxName);
            Field(Encoding.UTF8.GetBytes(member.User), ParserWire.MaxOwner);
            Field(Encoding.UTF8.GetBytes(member.Group), ParserWire.MaxOwner);
        }

        private void Field(ReadOnlySpan<byte> value, int limit)
        {
            if (value.Length > limit || value.Contains((byte)0))
            {
                throw new InvalidDataException();
            }
            writer.Write(value.Length);
            writer.Write(value);
        }

        public void MemberData(ReadOnlySpan<byte> data) { }
        public void MemberEnd() { }
    }
}
