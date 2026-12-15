using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Custos.SnapshotParser;

/// <summary>The parent creates the process already confined. Verify its primary token and
/// job before accepting the first byte. Starting the executable directly must fail closed.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsIsolation
{
    internal static void Enter()
    {
        const uint tokenQuery = 8;
        const int tokenIsAppContainer = 29;
        const int tokenCapabilities = 30;
        const int tokenIsLessPrivilegedAppContainer = 46;
        const int extendedJobLimits = 9;
        const uint activeProcess = 8, processMemory = 0x100, killOnClose = 0x2000;
        const uint required = activeProcess | processMemory | killOnClose;

        if (!Environment.Is64BitProcess || OpenProcessToken(GetCurrentProcess(), tokenQuery, out var token) == 0)
        {
            throw new UnauthorizedAccessException();
        }
        using (token)
        {
            if (TokenValue(token, tokenIsAppContainer) != 1 || TokenValue(token, tokenIsLessPrivilegedAppContainer) != 1
                || TokenValue(token, tokenCapabilities) != 0)
            {
                throw new UnauthorizedAccessException();
            }
        }

        // A null job handle queries the immediate job, including in a nested build environment.
        if (QueryInformationJobObject(0, extendedJobLimits, out var job, sizeof(JobLimits), 0) == 0
            || (job.Flags & required) != required || job.ProcessCount != 1
            || job.ProcessMemory is 0 or > 512UL * 1024 * 1024)
        {
            throw new UnauthorizedAccessException();
        }
    }

    private static uint TokenValue(SafeAccessTokenHandle token, int information)
    {
        // A Boolean DWORD or the count at the start of TOKEN_GROUPS. A longer list
        // is also a refusal. There are no allowed capabilities, including loopback.
        uint* values = stackalloc uint[16];
        if (GetTokenInformation(token, information, values, 16 * sizeof(uint), out int length) == 0 || length < sizeof(uint))
        {
            throw new UnauthorizedAccessException();
        }
        return values[0];
    }

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, Win64 layout.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct JobLimits
    {
        [FieldOffset(16)] internal uint Flags;
        [FieldOffset(40)] internal uint ProcessCount;
        [FieldOffset(112)] internal ulong ProcessMemory;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("advapi32.dll")]
    private static partial int OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll")]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int information, uint* values, int bytes, out int returned);

    [LibraryImport("kernel32.dll")]
    private static partial int QueryInformationJobObject(nint job, int information, out JobLimits limits, int bytes, nint returned);
}
