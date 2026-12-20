# Windows PowerShell 5.1+ or pwsh. Run once per window state.
# CPU rates are interval averages. 100 cpu_one_pct is one logical processor.
# top_tid is the busiest readable thread present at both ends of the interval.
# -AsObject returns one record per process and sample, with null for missing counters.
# HasDwmRenderTimerLoop checks both GUI snapshots. Null means unknown or not applicable.
[CmdletBinding()]
param(
    [ValidateRange(1, 120)] [int]$Samples = 6,
    [ValidateRange(1, 300)] [int]$IntervalSeconds = 5,
    [switch]$AsObject
)

$logical = [Environment]::ProcessorCount
$native = $false
if ($env:OS -eq 'Windows_NT') {
    try {
        if (-not ('CustosIdleNative' -as [type])) {
            Add-Type -ErrorAction Stop -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class CustosIdleNative {
    [DllImport("kernel32.dll")] public static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32.dll")] static extern IntPtr OpenThread(uint access, bool inherit, int tid);
    [DllImport("kernel32.dll")] static extern int GetProcessIdOfThread(IntPtr thread);
    [DllImport("kernel32.dll")] static extern int GetThreadDescription(IntPtr thread, out IntPtr text);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr text);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

    public static string Kind(int pid, int tid) {
        IntPtr thread = OpenThread(0x0800, false, tid); // THREAD_QUERY_LIMITED_INFORMATION
        if (thread == IntPtr.Zero) return "unavailable";
        IntPtr text = IntPtr.Zero;
        try {
            if (GetProcessIdOfThread(thread) != pid || GetThreadDescription(thread, out text) < 0 ||
                text == IntPtr.Zero) return "unavailable";
            string name = Marshal.PtrToStringUni(text);
            switch (name) {
                case "DwmRenderTimerLoop": return "DwmRenderTimerLoop";
                case ".NET TP Worker": return "DotNetTPWorker";
                case ".NET Finalizer": return "DotNetFinalizer";
                case "CUSTOS runs": return "CustosRunner";
                case "CUSTOS restore": return "CustosRestore";
                case "": return "unnamed";
            }
            return name.StartsWith("Avalonia", StringComparison.Ordinal) ? "Avalonia" : "other";
        } finally {
            if (text != IntPtr.Zero) LocalFree(text);
            CloseHandle(thread);
        }
    }
}
'@
        }
        $native = $true
        $active = [CustosIdleNative]::GetActiveProcessorCount(0xffff) # All processor groups
        if ($active -gt 0) { $logical = $active }
    } catch {
        # Native helpers are optional on restricted hosts.
        $native = $false
    }
}

function Read-CustosCounter($Item) {
    try {
        $started = $Item.StartTime
        $cpu = $Item.TotalProcessorTime
        $stamp = [Diagnostics.Stopwatch]::GetTimestamp()
        # Property reads can return null on access denied or process/thread exit.
        if ($started -is [datetime] -and $cpu -is [timespan]) {
            return @{ Started = $started; Ticks = $cpu.Ticks; Stamp = $stamp }
        }
    } catch { return $null }
}

function Test-CustosDwmTimer($Process) {
    try {
        # A thread can exit between enumeration and OpenThread. Retry once with
        # a fresh list. A thread we still cannot inspect precludes a negative.
        for ($pass = 0; $pass -lt 2; $pass++) {
            if ($pass -gt 0) { $Process.Refresh() }
            $threads = $Process.Threads
            if ($null -eq $threads -or $threads.Count -eq 0) { return $null }
            $complete = $true
            foreach ($thread in $threads) {
                $kind = [CustosIdleNative]::Kind($Process.Id, $thread.Id)
                if ($kind -eq 'DwmRenderTimerLoop') { return $true }
                if (-not $kind -or $kind -eq 'unavailable') { $complete = $false }
            }
            if ($complete) { return $false }
        }
    } catch { return $null }
    return $null
}

function Get-CustosSnapshot {
    $snapshot = @{}
    foreach ($name in 'Custos', 'CustosService') {
        try {
            $processes = [Diagnostics.Process]::GetProcessesByName($name)
        } catch {
            $snapshot[$name] = @{ Name = $name; Id = $null; State = 'unavailable' }
            continue
        }
        if ($processes.Length -eq 0) {
            $snapshot[$name] = @{ Name = $name; Id = $null; State = 'not_running' }
        }
        foreach ($process in $processes) {
            $row = @{ Name = $name; Id = $process.Id; Cpu = Read-CustosCounter $process; Threads = @{}; DwmTimer = $null }
            $snapshot["$name-$($row.Id)"] = $row
            try {
                if ($native -and $name -eq 'Custos') {
                    $row.DwmTimer = Test-CustosDwmTimer $process
                }
                if ($null -eq $row.Cpu) { continue }
                foreach ($thread in $process.Threads) {
                    $row.Threads[$thread.Id] = Read-CustosCounter $thread
                }
            } catch {
                # The process counter remains usable when thread enumeration fails.
                $row.Threads.Clear()
            } finally {
                $process.Dispose()
            }
        }
    }
    return $snapshot
}

function Get-CustosRate($Before, $After) {
    if ($null -eq $Before -or $null -eq $After -or $Before.Started -ne $After.Started -or
        $After.Ticks -lt $Before.Ticks -or $After.Stamp -le $Before.Stamp) { return $null }
    $seconds = ($After.Stamp - $Before.Stamp) / [Diagnostics.Stopwatch]::Frequency
    $pct = 100.0 * ($After.Ticks - $Before.Ticks) / [TimeSpan]::TicksPerSecond / $seconds
    return @{ Seconds = $seconds; Percent = $pct }
}

function Get-CustosSample($Before, $After, $Number) {
    $result = [pscustomobject]@{
        ProcessName = $After.Name
        Id = $After.Id
        Sample = $Number
        State = 'unavailable'
        LogicalProcessors = $logical
        ElapsedSeconds = $null
        CpuOnePercent = $null
        CpuMachinePercent = $null
        TopId = $null
        TopOnePercent = $null
        TopKind = 'unavailable'
        HasDwmRenderTimerLoop = $null
    }
    if ($null -eq $After.Id) {
        $result.State = $After.State
        return $result
    }
    if ($After.DwmTimer) { $result.HasDwmRenderTimerLoop = $true }
    if ($null -eq $Before) { return $result }
    $rate = Get-CustosRate $Before.Cpu $After.Cpu
    if ($null -eq $rate) { return $result }
    if ($Before.DwmTimer) {
        $result.HasDwmRenderTimerLoop = $true
    } elseif ($Before.DwmTimer -eq $false -and $After.DwmTimer -eq $false) {
        $result.HasDwmRenderTimerLoop = $false
    }
    $result.State = 'ok'
    $result.ElapsedSeconds = $rate.Seconds
    $result.CpuOnePercent = $rate.Percent
    $result.CpuMachinePercent = $rate.Percent / $logical
    foreach ($tid in $After.Threads.Keys) {
        $threadRate = Get-CustosRate $Before.Threads[$tid] $After.Threads[$tid]
        if ($null -ne $threadRate -and
            ($null -eq $result.TopOnePercent -or $threadRate.Percent -gt $result.TopOnePercent)) {
            $result.TopOnePercent = $threadRate.Percent
            if ($threadRate.Percent -gt 0) { $result.TopId = $tid }
        }
    }
    if ($native -and $null -ne $result.TopId) {
        try { $result.TopKind = [CustosIdleNative]::Kind($result.Id, $result.TopId) }
        catch { $result.TopKind = 'unavailable' } # Older Windows versions
        if ($result.ProcessName -eq 'Custos' -and $result.TopKind -eq 'DwmRenderTimerLoop') {
            $result.HasDwmRenderTimerLoop = $true
        }
    }
    return $result
}

if (-not $AsObject) { "logical_processors=$logical samples=$Samples interval_s=$IntervalSeconds" }
$previous = Get-CustosSnapshot
for ($sample = 1; $sample -le $Samples; $sample++) {
    Start-Sleep -Seconds $IntervalSeconds
    $current = Get-CustosSnapshot
    foreach ($key in $current.Keys | Sort-Object) {
        $row = Get-CustosSample $previous[$key] $current[$key] $sample
        if ($AsObject) {
            $row
            continue
        }
        $processId = if ($null -eq $row.Id) { '-' } else { $row.Id }
        $prefix = "sample=$sample process=$($row.ProcessName).exe pid=$processId"
        $timer = ''
        if ($row.ProcessName -eq 'Custos') {
            $flag = if ($null -eq $row.HasDwmRenderTimerLoop) { 'unavailable' } else { $row.HasDwmRenderTimerLoop.ToString().ToLowerInvariant() }
            $timer = " dwm_render_timer=$flag"
        }
        if ($row.State -ne 'ok') {
            "$prefix state=$($row.State)$timer"
            continue
        }
        $topId = $row.TopId
        $top = $row.TopOnePercent
        if ($null -eq $top) {
            $topId = 'unavailable'
            $top = 'unavailable'
        } elseif ($top -eq 0) {
            $topId = 'none'
        }
        [string]::Format([Globalization.CultureInfo]::InvariantCulture,
            "$prefix elapsed_s={0:F3} cpu_one_pct={1:F2} cpu_machine_pct={2:F2} top_tid=$topId top_one_pct={3:F2} top_kind=$($row.TopKind)$timer",
            [object[]]@($row.ElapsedSeconds, $row.CpuOnePercent, $row.CpuMachinePercent, $top))
    }
    $previous = $current
}
