using System.IO.Compression;
using Custos.Core.Archives;
using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class RecoveryCatalogTests
{
    private static ReadOnlySpan<byte> Start =>
        """{"format":"custos-set","format_version":1,"task_id":"task","run_id":"run","files":["""u8;

    [Theory]
    [InlineData(ArchiveFormats.Zip)]
    [InlineData(ArchiveFormats.SevenZip)]
    public void Scan_drains_a_large_entry_but_does_not_buffer_its_file_list(string format)
    {
        using var temp = new TempFolder();
        temp.WriteFile("batch." + format, "stub", DateTime.UtcNow);
        byte[] chunk = new byte[128 * 1024];
        Array.Fill(chunk, (byte)' ');
        long allocated = 0;
        var provider = new TestArchives((output, _) =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            output.Write(Start);
            for (int i = 0; i < 160; i++)
            {
                output.Write(chunk, 0, chunk.Length);
            }
            output.Write("]}"u8);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            return ExtractOutcome.Ok;
        });
        var set = Assert.Single(SetCatalog.Scan(temp.Path, "task", new ArchiveAccess(provider, null)));
        Assert.Equal("run", set.Header.RunId);
        Assert.Equal(format, set.Format);
        // The synthetic reader reuses one chunk. Growing a MemoryStream to 20 MiB would be visible here.
        Assert.InRange(allocated, 0L, 1024L * 1024);
    }

    [Fact]
    public void Nested_files_and_a_split_property_before_the_header_end_do_not_stop_the_scan()
    {
        using var temp = new TempFolder();
        temp.WriteFile("batch.zip", "stub", DateTime.UtcNow);
        var provider = new TestArchives((output, _) =>
        {
            output.Write("""{"extra":{"files":[]},"task_id":"task","padding":"""u8);
            byte[] spaces = new byte[96 * 1024];
            Array.Fill(spaces, (byte)' ');
            output.Write(spaces);
            output.Write("""0,"run_id":"run","fil"""u8);
            output.Write("""es":[]}"""u8);
            return ExtractOutcome.Ok;
        });
        var set = Assert.Single(SetCatalog.Scan(temp.Path, "task", new ArchiveAccess(provider, null)));
        Assert.Equal("run", set.Header.RunId);
    }

    [Fact]
    public void The_header_limit_applies_before_the_file_list_even_if_the_entry_size_is_underreported()
    {
        using var temp = new TempFolder();
        temp.WriteFile("batch.7z", "stub", DateTime.UtcNow);
        var provider = new TestArchives((output, _) =>
        {
            byte[] spaces = new byte[128 * 1024];
            Array.Fill(spaces, (byte)' ');
            for (int i = 0; i < 128; i++)
            {
                output.Write(spaces);
            }
            output.Write(Start);
            output.Write("]}"u8);
            return ExtractOutcome.Ok;
        });
        var problems = new List<string>();
        Assert.Empty(SetCatalog.Scan(temp.Path, "task", new ArchiveAccess(provider, null), (_, text) => problems.Add(text)));
        Assert.Contains("header", Assert.Single(problems), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ExtractOutcome.WrongPassword)]
    [InlineData(ExtractOutcome.Damaged)]
    [InlineData(ExtractOutcome.Truncated)]
    public void An_extraction_error_takes_precedence_over_a_readable_prefix(ExtractOutcome outcome)
    {
        using var temp = new TempFolder();
        temp.WriteFile("batch.7z", "stub", DateTime.UtcNow);
        var provider = new TestArchives((output, _) =>
        {
            output.Write(Start);
            output.Write("]}"u8);
            return outcome;
        });
        var problems = new List<string>();
        Assert.Empty(SetCatalog.Scan(temp.Path, "task", new ArchiveAccess(provider, null), (_, text) => problems.Add(text)));
        Assert.Equal(outcome == ExtractOutcome.WrongPassword ? Messages.ArchiveWrongPassword
            : Messages.Format(Messages.ArchiveItemDamaged, SetManifest.FileName), Assert.Single(problems));
    }

    [Fact]
    public void Cancellation_reaches_the_reader_and_does_not_cache_the_cancelled_scan()
    {
        using var temp = new TempFolder();
        temp.WriteFile("batch.zip", "stub", DateTime.UtcNow);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var store = new LocalStore(temp.Path) { Cancellation = cancel.Token };
        int attempts = 0;
        var provider = new TestArchives((output, token) =>
        {
            Assert.Equal(store.Cancellation, token);
            output.Write(Start);
            output.Write("]}"u8);
            if (++attempts == 1)
            {
                cancel.Cancel();
            }
            return ExtractOutcome.Ok;
        });
        var access = new ArchiveAccess(provider, null, store);
        Assert.ThrowsAny<OperationCanceledException>(() => SetCatalog.Scan(temp.Path, "task", access));
        store.Cancellation = TestContext.Current.CancellationToken;
        Assert.Single(SetCatalog.Scan(temp.Path, "task", access));
        Assert.Equal(2, attempts);
        store.Cancellation = cancel.Token;
        Assert.ThrowsAny<OperationCanceledException>(() => SetCatalog.Scan(temp.Path, "task", access));
    }

    [Fact]
    public void A_real_zip_with_a_changed_byte_after_the_header_fails_its_crc()
    {
        using var temp = new TempFolder();
        string path = temp.Combine("batch.zip");
        using (var file = File.Create(path))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        using (var output = zip.CreateEntry(SetManifest.FileName, CompressionLevel.NoCompression).Open())
        {
            output.Write(Start);
            byte[] spaces = new byte[256 * 1024];
            Array.Fill(spaces, (byte)' ');
            output.Write(spaces);
            output.Write("]}"u8);
        }
        using (var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = 100 * 1024;
            Assert.Equal((int)' ', file.ReadByte());
            file.Position--;
            file.WriteByte((byte)'\t'); // Still valid JSON, with a different checksum.
        }
        var problems = new List<string>();
        var access = new ArchiveAccess(new TestPlatform().Archives, null);
        Assert.Empty(SetCatalog.Scan(temp.Path, "task", access, (_, text) => problems.Add(text)));
        Assert.Equal(Messages.Format(Messages.ArchiveItemDamaged, SetManifest.FileName), Assert.Single(problems));
    }

    private sealed class TestArchives(Func<Stream, CancellationToken, ExtractOutcome> extract) : IArchiveProvider
    {
        public string? SevenZipVersion => null;
        public IArchiveWriter CreateWriter(string format) => throw new NotSupportedException();
        public IArchiveReader OpenReader(string format, Stream stream, string? password) => new Reader(stream, extract);
    }

    private sealed class Reader(Stream input, Func<Stream, CancellationToken, ExtractOutcome> extract) : IArchiveReader
    {
        public IReadOnlyList<ArchiveEntry> Entries { get; } =
            [new ArchiveEntry { Index = 0, Path = SetManifest.FileName, Size = 1 }];

        public void Extract(IReadOnlyCollection<int> indexes, Func<ArchiveEntry, Stream?> target,
            Action<ArchiveEntry, ExtractOutcome> done, CancellationToken cancellationToken)
        {
            var entry = Entries[Assert.Single(indexes)];
            done(entry, extract(target(entry)!, cancellationToken));
        }

        public void Dispose() => input.Dispose();
    }
}
