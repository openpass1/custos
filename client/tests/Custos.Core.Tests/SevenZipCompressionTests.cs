using Custos.Core.Archives.SevenZip;
using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Tests;

public sealed class SevenZipCompressionTests
{
    private const long MiB = 1024 * 1024;

    [Theory]
    [InlineData(5, 1296)]
    [InlineData(7, 3600)]
    public void Estimate_includes_the_input_and_output_buffers_of_parallel_blocks(int level, long expectedMiB)
    {
        Assert.Equal(expectedMiB * MiB, SevenZipCompression.Estimate(level, dictionaryBytes: null, threads: null, physicalCores: 4));
    }

    [Fact]
    public void Auto_reduces_parallelism_before_reducing_the_dictionary()
    {
        var options = new ArchiveOptions { Level = 7 };
        var plan = SevenZipCompression.Fit(options, 4, 1400 * MiB);
        Assert.NotNull(plan);
        Assert.Equal(128 * MiB, plan.DictionaryBytes);
        Assert.InRange(plan.Threads, 1, 3);
        Assert.True(plan.EstimatedBytes <= 1400 * MiB);

        options.SevenZipThreads = 4;
        plan = SevenZipCompression.Fit(options, 4, 1400 * MiB);
        Assert.NotNull(plan);
        Assert.Equal(4, plan.Threads);
        Assert.True(plan.DictionaryBytes < 128 * MiB);

        options.SevenZipDictionaryBytes = 128 * (int)MiB;
        Assert.Null(SevenZipCompression.Fit(options, 4, 1400 * MiB));
    }

    [Fact]
    public void Auto_tries_the_minimum_before_giving_up()
    {
        long minimum = SevenZipCompression.Estimate(7, SevenZipCompression.MinDictionaryBytes, 1, 4);
        var options = new ArchiveOptions { Level = 7 };
        var plan = SevenZipCompression.Fit(options, 4, minimum);
        Assert.NotNull(plan);
        Assert.Equal(1, plan.Threads);
        Assert.Equal(SevenZipCompression.MinDictionaryBytes, plan.DictionaryBytes);
        Assert.Null(SevenZipCompression.Fit(options, 4, minimum - 1));
    }

    [Fact]
    public void Low_commit_and_low_ram_both_cap_the_budget()
    {
        var memory = new WindowsBackupResources.MemoryStatus
        {
            AvailablePhysical = 6 * 1024 * (ulong)MiB,
            AvailablePageFile = 2 * 1024 * (ulong)MiB,
            AvailableVirtual = 16 * 1024 * (ulong)MiB,
        };
        Assert.Equal((2 * 1024 - 256) * MiB, memory.ToCompressionMemory().CompressionBudget());

        memory.AvailablePhysical = 2 * 1024 * (ulong)MiB;
        memory.AvailablePageFile = 12 * 1024 * (ulong)MiB;
        Assert.Equal((2 * 1024 - 256) * MiB, memory.ToCompressionMemory().CompressionBudget());
    }

    [Fact]
    public void A_small_process_limit_leaves_headroom_for_the_encoder_and_other_work()
    {
        const long limit = 128 * MiB;
        var resources = new CompressionMemory(16 * 1024 * MiB, AvailableLimitBytes: limit);
        long budget = resources.CompressionBudget();
        Assert.InRange(budget, 64 * MiB, limit - 1);
        Assert.Equal(0, (resources with { AvailableLimitBytes = 0 }).CompressionBudget());
    }
}
