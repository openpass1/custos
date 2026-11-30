using System.Runtime.InteropServices;
using Custos.Core.Backup;

namespace Custos.Service.Platform;

/// <summary>RAM and physical core topology for LZMA2 on macOS.</summary>
internal static unsafe partial class MacCompressionResources
{
    private const int HostVmInfo64 = 4;
    private const uint VmStatisticsRevision1Count = 38;
    private const uint PressureNormal = 1;
    private const uint PressureCritical = 4;
    // Keep a single Mach host send right for the lifetime of the service.
    private static readonly Lazy<uint> Host = new(() => OperatingSystem.IsMacOS() ? MachHostSelf() : 0);
    private static readonly Lazy<int?> Cores = new(() => ReadUInt32("hw.physicalcpu") is > 0 and <= int.MaxValue and var count
        ? (int)count : null);

    public static int? PhysicalCores => Cores.Value;

    public static CompressionMemory? ReadMemory()
    {
        uint host = Host.Value;
        if (host == 0 || HostPageSize(host, out nuint pageSize) != 0 || pageSize == 0)
        {
            return null;
        }

        uint count = (uint)(sizeof(VmStatistics64) / sizeof(uint));
        if (HostStatistics(host, HostVmInfo64, out var stats, ref count) != 0 || count < VmStatisticsRevision1Count)
        {
            return null;
        }

        uint? pressure = ReadUInt32("kern.memorystatus_vm_pressure_level");
        long pages = AvailablePages(stats.Free, stats.Inactive, stats.Purgeable, stats.Internal, pressure);
        return new CompressionMemory(pages * (long)pageSize);
    }

    internal static long AvailablePages(uint free, uint inactive, uint purgeable, uint anonymous, uint? pressure)
    {
        if (pressure == PressureCritical)
        {
            return 0;
        }

        if (pressure != PressureNormal)
        {
            return free;
        }

        // The free count already contains speculative pages. Inactive pages include anonymous memory;
        // subtract all pageable anonymous pages to bound the file-backed portion from below. Purgeable
        // and inactive cache counts can overlap, so use the larger estimate. Swap is not part of this budget.
        long fileCache = Math.Max(0L, (long)inactive - anonymous);
        return free + Math.Max(purgeable, fileCache);
    }

    private static uint? ReadUInt32(string name)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }

        uint value;
        nuint size = sizeof(uint);
        return SysctlByName(name, &value, ref size, null, 0) == 0 && size == sizeof(uint) ? value : null;
    }

    // The aligned vm_statistics64 revision 2 layout in XNU's mach/vm_statistics.h (64-bit macOS).
    [StructLayout(LayoutKind.Explicit, Size = 160)]
    private struct VmStatistics64
    {
        [FieldOffset(0)] public uint Free;
        [FieldOffset(8)] public uint Inactive;
        [FieldOffset(88)] public uint Purgeable;
        [FieldOffset(140)] public uint Internal;
    }

    [LibraryImport("libc", EntryPoint = "sysctlbyname", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SysctlByName(string name, void* oldValue, ref nuint oldLength, void* newValue, nuint newLength);

    [LibraryImport("libc", EntryPoint = "mach_host_self")]
    private static partial uint MachHostSelf();

    [LibraryImport("libc", EntryPoint = "host_page_size")]
    private static partial int HostPageSize(uint host, out nuint pageSize);

    [LibraryImport("libc", EntryPoint = "host_statistics64")]
    private static partial int HostStatistics(uint host, int flavor, out VmStatistics64 info, ref uint count);
}
