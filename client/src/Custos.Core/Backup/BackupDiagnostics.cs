using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Custos.Core.Backup;

/// <summary>Opt-in diagnostics for one run. Progress samples are bounded and carry no paths or credentials.</summary>
internal sealed partial class BackupDiagnostics(IRunLog log)
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(30);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _stageStarted;
    private TimeSpan _lastSample;
    private string _stage = "start";

    public void Write(FormattableString message) =>
        log.Write(RunLogLevel.Debug, message.ToString(CultureInfo.InvariantCulture));

    public void Stage(string stage)
    {
        if (_stage == stage)
        {
            return;
        }

        var now = _clock.Elapsed;
        Write($"Stage {stage}: previous={_stage}, previous_ms={(now - _stageStarted).TotalMilliseconds:F0}, elapsed_ms={now.TotalMilliseconds:F0}");
        _stage = stage;
        _stageStarted = now;
    }

    public void Sample(BackupProgress progress)
    {
        var now = _clock.Elapsed;
        if (now - _lastSample < SampleInterval)
        {
            return;
        }

        _lastSample = now;
        Write($"Progress: stage={_stage}, files={progress.FilesDone}/{progress.FilesTotal}, bytes={progress.BytesDone}/{progress.BytesTotal}, bytes_per_second={progress.SpeedBps}");
        Memory("progress");
    }

    public void Error(string operation, Exception error)
    {
        Write($"Failed: stage={_stage}, operation={operation}, exception={error.GetType().Name}, hresult=0x{error.HResult:X8}");
        if (error.InnerException is { } inner)
        {
            Write($"Inner error: exception={inner.GetType().Name}, hresult=0x{inner.HResult:X8}");
        }

        Memory("failure");
    }

    public void Memory(string when)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            Write($"Memory ({when}, bytes): working_set={process.WorkingSet64}, private={process.PrivateMemorySize64}, peak_working_set_since_start={process.PeakWorkingSet64}, managed={GC.GetTotalMemory(false)}");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            Write($"Process memory unavailable: exception={ex.GetType().Name}, hresult=0x{ex.HResult:X8}");
        }

        if (OperatingSystem.IsWindows())
        {
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref memory))
            {
                Write($"Windows memory ({when}, bytes): physical_available={memory.AvailablePhysical}/{memory.TotalPhysical}, commit_available={memory.AvailablePageFile}, process_commit_limit={memory.TotalPageFile}, virtual_available={memory.AvailableVirtual}");
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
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
    }

#if CUSTOS_LEGACY
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
#else
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);
#endif
}
