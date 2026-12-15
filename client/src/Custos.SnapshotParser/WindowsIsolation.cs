using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Custos.Core.Remote;
using Microsoft.Win32.SafeHandles;

namespace Custos.SnapshotParser;

/// <summary>The parent creates the process already confined. Verify its primary token and
/// job before accepting the first byte. Starting the executable directly must fail closed.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsIsolation
{
    internal static FileStream OpenPipe(FileAccess access)
    {
        nint handle = GetStdHandle(access == FileAccess.Read ? -10 : -11);
        var pipe = new SafeFileHandle(handle, ownsHandle: false);
        const uint fileTypePipe = 3;
        if (pipe.IsInvalid || GetFileType(pipe) != fileTypePipe)
        {
            throw new UnauthorizedAccessException();
        }
        return new FileStream(pipe, access, bufferSize: 1);
    }

    // Only the test launcher reads this pre-input failure code. No paths, process
    // identifiers, worker diagnostics or tokens are written to either pipe.
    internal static int CheckConfinement()
    {
        const uint tokenQuery = 8;
        const int tokenIsAppContainer = 29;
        const int tokenCapabilities = 30;
        const int extendedJobLimits = 9;
        const uint activeProcess = 8, processMemory = 0x100, killOnClose = 0x2000;
        const uint required = activeProcess | processMemory | killOnClose;

        if (!Environment.Is64BitProcess || OpenProcessToken(GetCurrentProcess(), tokenQuery, out var token) == 0)
        {
            return 80;
        }
        // Record independent failures without requesting any data from the receiver.
        const int package = 1, privileges = 2, capabilities = 4, limits = 8, desktop = 16;
        int failures = 0;
        using (token)
        {
            if (TokenValue(token, tokenIsAppContainer) != 1)
            {
                failures |= package;
            }
            if (!IsLessPrivileged(token))
            {
                failures |= privileges;
            }
            if (!HasOnlyRuntimeCapability(token, tokenCapabilities))
            {
                failures |= capabilities;
            }
        }

        // A null job handle queries the immediate job, including in a nested build environment.
        if (QueryInformationJobObject(0, extendedJobLimits, out var job, sizeof(JobLimits), 0) == 0
            || (job.Flags & required) != required || job.ProcessCount != 1
            || job.ProcessMemory is 0 or > 512UL * 1024 * 1024)
        {
            failures |= limits;
        }
        const int systemCallDisable = 4;
        if (GetProcessMitigationPolicy(GetCurrentProcess(), systemCallDisable, out uint flags, sizeof(uint)) == 0
            || (flags & 1u) == 0)
        {
            failures |= desktop;
        }
        return failures == 0 ? 0 : 0x100 | failures;
    }

    private static bool IsLessPrivileged(SafeAccessTokenHandle token)
    {
        const int tokenIsLessPrivilegedAppContainer = 46;
        if (TokenValue(token, tokenIsLessPrivilegedAppContainer) == 1)
        {
            return true;
        }

        // Some Windows builds do not surface the LPAC flag via GetTokenInformation.
        // Check the OS-issued token attribute for exclusion from ALL APPLICATION PACKAGES.
        // Neither a normal AppContainer nor a failed query counts as confirmation.
        const string attribute = "WIN://NOALLAPPPKG";
        const int capacity = 512;
        byte* data = stackalloc byte[capacity];
        fixed (char* name = attribute)
        {
            var key = new UnicodeName
            {
                Length = (ushort)(attribute.Length * sizeof(char)),
                MaximumLength = (ushort)((attribute.Length + 1) * sizeof(char)),
                Buffer = name,
            };
            if (NtQuerySecurityAttributesToken(token, in key, 1, data, capacity, out int length) != 0
                || length is < 56 or > capacity)
            {
                return false;
            }
            // TOKEN_SECURITY_ATTRIBUTES_INFORMATION and one TOKEN_SECURITY_ATTRIBUTE_V1, Win64.
            if (*(ushort*)data != 1 || *(uint*)(data + 4) != 1)
            {
                return false;
            }
            byte* item = *(byte**)(data + 8);
            if (item < data + 16 || item > data + length - 40 || *(ushort*)(item + 16) == 0)
            {
                return false;
            }
            var found = *(UnicodeName*)item;
            return found.Length == key.Length && found.Buffer >= (char*)data
                && found.Buffer <= (char*)(data + length - key.Length)
                && new ReadOnlySpan<char>(found.Buffer, attribute.Length).SequenceEqual(attribute.AsSpan());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeName
    {
        internal ushort Length;
        internal ushort MaximumLength;
        internal char* Buffer;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySecurityAttributesToken(SafeAccessTokenHandle token, in UnicodeName name,
        uint count, byte* data, int bytes, out int returned);

    private static bool HasOnlyRuntimeCapability(SafeAccessTokenHandle token, int information)
    {
        // TOKEN_GROUPS, Win64. Exactly one SID_AND_ATTRIBUTES. Anything else,
        // including an extra capability or a truncated reply, is a refusal.
        const int capacity = 256;
        uint* group = stackalloc uint[capacity / sizeof(uint)];
        const uint enabled = 4;
        if (GetTokenInformation(token, information, group, capacity, out int length) == 0
            || length < 24 || group[0] != 1 || (group[4] & enabled) == 0)
        {
            return false;
        }
        nint sid = *(nint*)(group + 2);
        return sid != 0 && new SecurityIdentifier(sid).Value == ParserWire.WindowsCom;
    }

    private static uint TokenValue(SafeAccessTokenHandle token, int information)
    {
        uint* values = stackalloc uint[16];
        if (GetTokenInformation(token, information, values, 16 * sizeof(uint), out int length) == 0 || length < sizeof(uint))
        {
            return uint.MaxValue;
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
    private static partial nint GetStdHandle(int handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetFileType(SafeFileHandle handle);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("advapi32.dll")]
    private static partial int OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll")]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int information, uint* values, int bytes, out int returned);

    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessMitigationPolicy(nint process, int policy, out uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial int QueryInformationJobObject(nint job, int information, out JobLimits limits, int bytes, nint returned);
}
