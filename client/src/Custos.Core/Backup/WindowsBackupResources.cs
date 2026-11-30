using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Custos.Core.Backup;

/// <summary>The resources reported by Windows to the process that will run the backup.</summary>
public static partial class WindowsBackupResources
{
    private static readonly Lazy<int?> Cores = new(() => OperatingSystem.IsWindows() ? ReadCores() : null);

    public static int? PhysicalCores => Cores.Value;

    internal static MemoryStatus? ReadMemory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? status : null;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe int? ReadCores()
    {
        const int relationProcessorCore = 0;
        uint length = 0;
        _ = GetLogicalProcessorInformationEx(relationProcessorCore, null, ref length);
        if (length is 0 or > 1024 * 1024)
        {
            return null;
        }

        var buffer = new byte[length];
        fixed (byte* start = buffer)
        {
            if (!GetLogicalProcessorInformationEx(relationProcessorCore, start, ref length))
            {
                return null;
            }
        }

        nuint affinity = 0;
        if (GetActiveProcessorGroupCount() == 1)
        {
            _ = GetProcessAffinityMask(GetCurrentProcess(), out affinity, out _);
        }

        int count = 0;
        for (int offset = 0; offset < length;)
        {
            // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX: 8-byte header; PROCESSOR_RELATIONSHIP starts
            // with 24 bytes up to the first GROUP_AFFINITY. RelationProcessorCore has one group.
            var entry = buffer.AsSpan(offset, (int)length - offset);
            if (entry.Length < 32 + IntPtr.Size)
            {
                return null;
            }

            int size = MemoryMarshal.Read<int>(entry[4..]);
            if (size < 32 + IntPtr.Size || size > entry.Length)
            {
                return null;
            }

            nuint mask = MemoryMarshal.Read<nuint>(entry[32..]);
            if (affinity == 0 || (mask & affinity) != 0)
            {
                count++;
            }

            offset += size;
        }

        return count > 0 ? Math.Min(count, Environment.ProcessorCount) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;

        public readonly long CompressionBudget()
        {
            const long MiB = 1024 * 1024;
            long available = (long)Math.Min(long.MaxValue, Math.Min(AvailableVirtual, Math.Min(AvailablePhysical, AvailablePageFile)));
            long reserve = Math.Clamp(available / 8, 256 * MiB, 1024 * MiB);
            return Math.Max(0, available - reserve);
        }
    }

#if CUSTOS_LEGACY
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetLogicalProcessorInformationEx(int relationship, byte* buffer, ref uint length);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern ushort GetActiveProcessorGroupCount();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(IntPtr process, out nuint processMask, out nuint systemMask);
#else
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetLogicalProcessorInformationEx(int relationship, byte* buffer, ref uint length);

    [LibraryImport("kernel32.dll")]
    private static partial ushort GetActiveProcessorGroupCount();

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessAffinityMask(IntPtr process, out nuint processMask, out nuint systemMask);
#endif
}
