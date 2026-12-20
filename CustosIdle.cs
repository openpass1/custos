// Read-only Windows troubleshooting utility for CUSTOS. Build with the .NET Framework C# compiler.
// No elevation, files, trace, network, process control, arbitrary thread names or command lines.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

internal static class CustosIdle
{
    [DllImport("kernel32.dll")] private static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenThread(uint access, bool inherit, int tid);
    [DllImport("kernel32.dll")] private static extern int GetProcessIdOfThread(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern int GetThreadDescription(IntPtr thread, out IntPtr text);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr text);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr handle, out int processId);

    private sealed class Counter
    {
        public DateTime Started;
        public TimeSpan Cpu;
        public long Stamp;
        public int WindowThread;
        public readonly Dictionary<int, Counter> Threads = new Dictionary<int, Counter>();

        public double? Rate(Counter previous)
        {
            if (previous == null || Started != previous.Started || Cpu < previous.Cpu || Stamp <= previous.Stamp)
                return null;
            return (Cpu - previous.Cpu).TotalSeconds * 100.0 * Stopwatch.Frequency / (Stamp - previous.Stamp);
        }
    }

    private static string Kind(int pid, int tid, int windowThread)
    {
        if (tid == 0) return "none";
        if (tid == windowThread) return "MainWindow";
        IntPtr thread = OpenThread(0x0800, false, tid); // THREAD_QUERY_LIMITED_INFORMATION
        if (thread == IntPtr.Zero) return "unavailable";
        IntPtr text = IntPtr.Zero;
        try
        {
            if (GetProcessIdOfThread(thread) != pid || GetThreadDescription(thread, out text) < 0 ||
                text == IntPtr.Zero) return "unavailable";
            string name = Marshal.PtrToStringUni(text);
            switch (name)
            {
                case "DwmRenderTimerLoop": case "RenderLoop": case "RenderTimer": return name;
                case ".NET TP Worker": return "DotNetTPWorker";
                case ".NET TP Gate": return "DotNetTPGate";
                case ".NET Finalizer": return "DotNetFinalizer";
                case ".NET Timer": return "DotNetTimer";
                case ".NET Sockets": return "DotNetSockets";
                case ".NET Tiered Compilation Worker": return "DotNetTieredCompilation";
                case "CUSTOS runs": return "CustosRunner";
                case "CUSTOS restore": return "CustosRestore";
                case "": return "unnamed";
            }
            return name.StartsWith("Avalonia", StringComparison.Ordinal) ? "Avalonia" : "other";
        }
        catch (EntryPointNotFoundException) { return "unavailable"; }
        finally
        {
            if (text != IntPtr.Zero) LocalFree(text);
            CloseHandle(thread);
        }
    }

    private static Counter Read(Process p)
    {
        Counter row;
        try
        {
            row = new Counter { Started = p.StartTime, Cpu = p.TotalProcessorTime, Stamp = Stopwatch.GetTimestamp() };
        }
        catch (Exception) { return null; } // The service may run as another account.
        try
        {
            IntPtr hwnd = p.MainWindowHandle;
            int owner;
            if (hwnd != IntPtr.Zero)
            {
                int tid = GetWindowThreadProcessId(hwnd, out owner);
                if (owner == p.Id) row.WindowThread = tid;
            }
        }
        catch (Exception) { }
        try
        {
            foreach (ProcessThread t in p.Threads)
            {
                using (t)
                {
                    try
                    {
                        row.Threads[t.Id] = new Counter { Started = t.StartTime, Cpu = t.TotalProcessorTime,
                            Stamp = Stopwatch.GetTimestamp() };
                    }
                    catch (Exception) { } // Thread disappeared or inaccessible.
                }
            }
        }
        catch (Exception) { } // Still report process time.
        return row;
    }

    private static void Measure(string name, int sample, int processors,
        Dictionary<int, Counter> previous, Dictionary<int, Counter> current)
    {
        string prefix = "sample=" + sample + " process=" + name + ".exe";
        Process[] processes;
        try { processes = Process.GetProcessesByName(name); }
        catch (Exception)
        {
            if (sample > 0) Console.WriteLine(prefix + " state=unavailable");
            return;
        }
        if (processes.Length == 0 && sample > 0) Console.WriteLine(prefix + " state=not_running");
        foreach (Process p in processes)
        {
            using (p)
            {
                Counter row = Read(p);
                current[p.Id] = row;
                if (sample == 0) continue;
                Counter old;
                double? cpu = row != null && previous.TryGetValue(p.Id, out old) ? row.Rate(old) : null;
                string label = prefix + " pid=" + p.Id;
                if (cpu == null)
                {
                    Console.WriteLine(label + " state=unavailable");
                    continue;
                }
                old = previous[p.Id];
                double? top = null;
                int tid = 0;
                foreach (var t in row.Threads)
                {
                    Counter prior;
                    if (!old.Threads.TryGetValue(t.Key, out prior)) continue;
                    double? rate = t.Value.Rate(prior);
                    if (rate.HasValue && (!top.HasValue || rate > top))
                    {
                        top = rate;
                        if (rate > 0) tid = t.Key;
                    }
                }
                string idText = !top.HasValue ? "unavailable" : tid == 0 ? "none" : tid.ToString();
                string kind = top.HasValue ? Kind(p.Id, tid, row.WindowThread != 0 ? row.WindowThread : old.WindowThread) : "unavailable";
                Console.WriteLine("{0} cpu_one_pct={1:F2} cpu_machine_pct={2:F2} top_tid={3} top_one_pct={4} top_kind={5}",
                    label, cpu.Value, cpu.Value / processors, idText, top.HasValue ? top.Value.ToString("F2") : "unavailable", kind);
            }
        }
    }

    public static void Main(string[] args)
    {
        Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        int processors = Environment.ProcessorCount;
        try
        {
            int active = (int)GetActiveProcessorCount(ushort.MaxValue);
            if (active > 0) processors = active;
        }
        catch (EntryPointNotFoundException) { }
        Console.WriteLine("CUSTOS idle CPU | 3 x 5 s | logical_processors={0} | 100 cpu_one_pct = one processor", processors);
        Console.WriteLine("Local read-only measurement. Keep CUSTOS as it is for 15 seconds.");
        var previous = new Dictionary<int, Counter>();
        for (int sample = 0; sample <= 3; sample++)
        {
            if (sample > 0) Thread.Sleep(5000);
            var current = new Dictionary<int, Counter>();
            foreach (string name in new[] { "Custos", "CustosService" })
                Measure(name, sample, processors, previous, current);
            previous = current;
        }
        if (args.Length == 0 && !Console.IsOutputRedirected && !Console.IsInputRedirected)
        {
            Console.WriteLine("Done. Copy the Custos.exe lines, then press Enter to close.");
            Console.ReadLine();
        }
    }
}
