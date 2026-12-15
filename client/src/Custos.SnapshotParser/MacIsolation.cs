using System.Runtime.InteropServices;

namespace Custos.SnapshotParser;

/// <summary>Apply a process-wide Seatbelt profile before consuming any external bytes.</summary>
internal static partial class MacIsolation
{
    // Load the parser and open the anonymous pipes first. No paths, helper-supplied
    // parameters, Mach services, other processes, network or filesystem exceptions.
    private const string Profile = """
        (version 1)
        (deny default (with no-log))
        (allow signal (target self))
        (allow process-info* (target self))
        (if (defined? 'dynamic-code-generation)
            (allow dynamic-code-generation))
        """;

    internal static void Enter()
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            throw new PlatformNotSupportedException();
        }

        // A missing library, an unsupported sandbox operation or a failed profile
        // installation is fatal. Never start the receive loop without the sandbox.
        int status = SandboxInit(Profile, 0, out nint error);
        if (error != 0)
        {
            FreeError(error);
        }
        if (status != 0)
        {
            throw new UnauthorizedAccessException();
        }
    }

    private const string Sandbox = "/usr/lib/libsandbox.1.dylib";

    [LibraryImport(Sandbox, EntryPoint = "sandbox_init", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SandboxInit(string profile, ulong flags, out nint error);

    [LibraryImport(Sandbox, EntryPoint = "sandbox_free_error")]
    private static partial void FreeError(nint error);
}
