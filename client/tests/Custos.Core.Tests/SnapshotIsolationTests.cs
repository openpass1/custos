using System.Formats.Tar;
using System.Text;
using Custos.Core.Remote;

namespace Custos.Core.Tests;

public sealed class SnapshotIsolationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Local_health_check_exercises_the_reader_and_respects_cancellation()
    {
        Assert.True(SnapshotParserHealth.Check(Token));
        Assert.Throws<OperationCanceledException>(() => SnapshotParserHealth.Check(new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Worker_confirms_the_OS_sandbox_before_receiving_input_and_rejects_an_empty_stream()
    {
        using var child = ParserProcess.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var kill = timeout.Token.Register(child.Kill);
        using var reply = new BinaryReader(child.Output, Encoding.UTF8, leaveOpen: true);
        try
        {
            int version = reply.ReadInt32();
            if (version != ParserWire.Version)
            {
                // Only this locally built test process, before any input. Keep the production
                // protocol closed. Limit startup diagnostics and remove control characters.
                child.Input.Close();
                var prefix = BitConverter.GetBytes(version);
                byte[] startup = [.. prefix, .. reply.ReadBytes(768)];
                string reason = new(Encoding.ASCII.GetString(startup).Where(c => char.IsAsciiLetterOrDigit(c)
                    || c is ' ' or '.' or ',' or '(' or ')' or '-').ToArray());
                Assert.True(child.WaitForExit(2000));
                Assert.Fail($"Reader startup 0x{child.ExitCode:X8}. {reason}");
            }
        }
        catch (EndOfStreamException)
        {
            Assert.True(child.WaitForExit(2000));
            Assert.Fail($"Parser did not confirm isolation. Exit code 0x{child.ExitCode:X8}.");
        }
        child.Input.Write(new byte[4]);
        child.Input.Flush();
        Assert.Equal(ParserWire.Invalid, reply.ReadByte());
        Assert.True(child.WaitForExit(5000));
        Assert.Equal(65, child.ExitCode);
    }

    [Fact]
    public void Fragmented_pax_headers_and_binary_data_are_forwarded_from_the_original_stream()
    {
        byte[] body = new byte[ParserWire.Block * 3 + 73];
        new Random(11).NextBytes(body);
        string file = "site/" + new string('ф', 90);
        using var tar = new MemoryStream();
        using var payload = new MemoryStream(body);
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "site/"));
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, file) { DataStream = payload });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "site/link") { LinkName = "../outside" });
        }
        byte[] bytes = tar.ToArray();
        using var sink = new Capture();
        using var parser = new IsolatedTarParser(sink, "site", Token);
        foreach (var piece in bytes.Chunk(17011))
        {
            parser.Write(piece.AsSpan(0, 5));
            parser.Write(piece.AsSpan(5));
        }
        parser.Complete();
        Assert.Equal(bytes.Length, parser.Position);
        Assert.Equal(["site", file, "site/link"], sink.Names);
        Assert.Equal(body, sink.Data.ToArray());
        Assert.Equal(3, sink.Ends);
    }

    [Fact]
    public void Never_fall_back_to_in_process_parsing_after_a_worker_failure()
    {
        Assert.Throws<IOException>(() => new IsolatedTarParser(null, "site", () => throw new PlatformNotSupportedException(), Token));
        using var child = ParserProcess.Start();
        using var parser = new IsolatedTarParser(null, "site", () => child, Token);
        child.Kill();
        Assert.True(child.WaitForExit(5000));
        Assert.Throws<IOException>(() => parser.Write(new byte[512]));
    }

    [Fact]
    public void Reject_unsolicited_members_bad_lengths_and_invalid_protocol_versions()
    {
        Assert.Throws<IOException>(() => new IsolatedTarParser(null, "site", () => new Reply([0, 0, 0, 0]), Token));
        foreach (int length in new[] { int.MinValue, 0, 511, 1024, int.MaxValue })
        {
            using var parser = new IsolatedTarParser(null, "site", () => new Reply(
                [.. BitConverter.GetBytes(ParserWire.Version), ParserWire.Member, .. BitConverter.GetBytes(length)]), Token);
            Assert.Throws<InvalidDataException>(() => parser.Write(new byte[512]));
        }
    }

    [Fact]
    public void Single_zero_block_between_entries_is_not_accepted_as_another_header()
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "site"));
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "site/child"));
        }
        byte[] bytes = tar.ToArray();
        using var parser = new IsolatedTarParser(null, "site", Token);
        parser.Write(bytes.AsSpan(0, 512));
        parser.Write(new byte[512]);
        Assert.Throws<InvalidDataException>(() => parser.Write(bytes.AsSpan(512)));
    }

    private sealed class Reply(byte[] data) : IParserProcess
    {
        public Stream Input => Stream.Null;
        public Stream Output { get; } = new MemoryStream(data);
        public void Kill() { }
        public bool WaitForExit(int milliseconds) => true;
        public int ExitCode => 0;
        public void Dispose() => Output.Dispose();
    }

    private sealed class Capture : ITarSink, IDisposable
    {
        internal readonly List<string> Names = [];
        internal readonly MemoryStream Data = new();
        internal int Ends;
        public void MemberStart(TarMember member, ReadOnlySpan<byte> header) => Names.Add(Encoding.UTF8.GetString(member.Name));
        public void MemberData(ReadOnlySpan<byte> data) => Data.Write(data);
        public void MemberEnd() => Ends++;
        public void Dispose() => Data.Dispose();
    }
}
