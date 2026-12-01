using Custos.Core.Model;

namespace Custos.Core.Archives.SevenZip;

/// <summary>Memory estimates for the LZMA2 settings of 7-Zip 26.06.</summary>
public static class SevenZipCompression
{
    public const int MaxThreads = 256;
    public const int MinDictionaryBytes = 4 * 1024;
    public const int MaxDictionaryBytes = 1024 * 1024 * 1024;
    private const long MiB = 1024 * 1024;

    public static bool IsDictionarySize(int bytes) =>
        bytes is >= MinDictionaryBytes and <= MaxDictionaryBytes && (bytes & (bytes - 1)) == 0;

    public static long Estimate(int level, int? dictionaryBytes, int? threads, int physicalCores) =>
        level <= 0 ? 0 : EstimateLzma2(Math.Min(level, 9), Dictionary(level, dictionaryBytes), ThreadLimit(threads, physicalCores));

    /// <summary>Keep the dictionary first, then go down in powers of two if the automatic dictionary cannot fit.</summary>
    internal static SevenZipPlan? Fit(ArchiveOptions options, int physicalCores, long? budgetBytes)
    {
        int level = Math.Clamp(options.Level, 1, 9);
        int preferredDictionary = Dictionary(level, options.SevenZipDictionaryBytes);
        int preferredThreads = ThreadLimit(options.SevenZipThreads, physicalCores);
        int minThreads = options.SevenZipThreads.HasValue ? preferredThreads : 1;
        int minDictionary = options.SevenZipDictionaryBytes.HasValue ? preferredDictionary : MinDictionaryBytes;

        for (int dictionary = preferredDictionary; dictionary >= minDictionary; dictionary /= 2)
        {
            for (int threads = preferredThreads; threads >= minThreads; threads--)
            {
                long estimate = EstimateLzma2(level, dictionary, threads);
                if (budgetBytes is null || estimate <= budgetBytes.Value)
                {
                    return new SevenZipPlan(dictionary, threads, estimate, budgetBytes, options.SevenZipThreads is null);
                }
            }
        }

        return null;
    }

    private static int ThreadLimit(int? threads, int physicalCores) =>
        Math.Clamp(threads ?? physicalCores, 1, MaxThreads);

    private static int Dictionary(int level, int? bytes)
    {
        if (bytes is { } dictionary && IsDictionarySize(dictionary))
        {
            return dictionary;
        }

        // CMethodProps::Get_Lzma_DicSize and LzmaEncProps_Normalize use the width of size_t.
        int largestDefault = Environment.Is64BitProcess ? 8 : 6;
        int bits = level <= 4 ? Math.Max(level, 1) * 2 + 16 : Math.Min(level, largestDefault) + 20;
        return 1 << bits;
    }

    private static long EstimateLzma2(int level, long dictionary, int threads)
    {
        // MethodProps.cpp: memory for the match finder, hash table and LZMA worker.
        bool binaryTree = level >= 5;
        int lzmaThreads = binaryTree && threads >= 2 ? 2 : 1;
        int workers = threads / lzmaThreads;
        long hash = dictionary / 2 - 1;
        if (hash >= 1 << 24)
        {
            hash >>= 1;
        }

        hash |= binaryTree ? (1L << 16) - 1 : (1L << 18) - 1;
        long worker = (hash + 1) * 4 + dictionary * (binaryTree ? 8 : 4) + 2 * MiB;
        if (lzmaThreads == 2)
        {
            worker += 6 * MiB;
        }

        if (workers == 1)
        {
            // One worker uses a sliding input window instead of the block buffers below.
            long window = dictionary + 65536 + (lzmaThreads == 2 ? MiB : 0);
            return worker + window + window / 2;
        }

        // 7zHandlerOut.cpp: input and packed buffers of parallel blocks.
        long block = Math.Max(dictionary, Math.Clamp(dictionary * 4, MiB, 256 * MiB));
        int packed = workers + workers / 8 + 1;
        packed += block < 64 * MiB ? 1 : 0;
        packed += block < 16 * MiB ? 1 : 0;
        packed += block < 4 * MiB ? 1 : 0;
        return workers * (worker + block) + packed * block;
    }
}

internal sealed record SevenZipPlan(int DictionaryBytes, int Threads, long EstimatedBytes, long? BudgetBytes, bool AutomaticThreads);
