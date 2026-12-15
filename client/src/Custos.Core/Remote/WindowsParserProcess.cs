#if !CUSTOS_LEGACY
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Custos.Core.Remote;

/// <summary>Start the parser in a fresh, temporary low-privilege AppContainer (LPAC).
/// Only two anonymous pipes are inherited. The process has no networking capabilities,
/// no access to the agent's environment, and no ACL grants on the agent or its data.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsParserProcess : IParserProcess
{
    private readonly SafeProcessHandle _process;
    private readonly SafeFileHandle _job;
    private readonly string _image;
    private readonly string _profile;
    private readonly nint _desktop;

    private WindowsParserProcess(SafeProcessHandle process, SafeFileHandle job, string image, string profile, nint desktop, Stream input, Stream output)
    {
        _process = process;
        _job = job;
        _image = image;
        _profile = profile;
        _desktop = desktop;
        Input = input;
        Output = output;
    }

    public Stream Input { get; }
    public Stream Output { get; }

    internal static IParserProcess Start(string executable)
    {
        if (!Environment.Is64BitProcess || !Path.IsPathFullyQualified(executable)
            || !string.Equals(Path.GetFileName(executable), "custos-snapshot-parser.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException();
        }

        // A derived SID alone does not provision the AppContainer namespace on
        // every Windows host. Register a fresh empty profile, never reuse one.
        string name = "Custos.Parser." + Guid.NewGuid().ToString("N");
        int status = CreateAppContainerProfile(name, name, name, 0, 0, out nint sid);
        if (status != 0)
        {
            throw new Win32Exception(status, $"Cannot provision parser isolation (0x{status:X8}).");
        }
        try
        {
            return Start(executable, name, sid);
        }
        catch
        {
            _ = DeleteAppContainerProfile(name);
            throw;
        }
        finally
        {
            FreeSid(sid);
        }
    }

    private static WindowsParserProcess Start(string executable, string name, nint sid)
    {
        string image = Path.Combine(Path.GetTempPath(), name);
        CreateImageDirectory(image, new SecurityIdentifier(sid));
        AnonymousPipeServerStream? input = null;
        AnonymousPipeServerStream? output = null;
        SafeFileHandle? job = null;
        SafeProcessHandle? process = null;
        nint desktop = 0;
        try
        {
            StageFrameworkParser(executable, image);
            job = CreateJobObjectW(0, 0);
            const int extendedJobLimits = 9;
            const uint activeProcess = 8, processMemory = 0x100, killOnClose = 0x2000;
            var limits = new JobLimits
            {
                Flags = activeProcess | processMemory | killOnClose,
                ProcessCount = 1,
                ProcessMemory = 512UL * 1024 * 1024,
            };
            Check(!job.IsInvalid && SetInformationJobObject(job, extendedJobLimits, in limits, sizeof(JobLimits)) != 0);

            input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            desktop = CreatePrivateDesktop(name, new SecurityIdentifier(sid));
            process = Launch(Path.Combine(image, Path.GetFileName(executable)), image, name, sid, job.DangerousGetHandle(),
                input.ClientSafePipeHandle.DangerousGetHandle(), output.ClientSafePipeHandle.DangerousGetHandle());
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            return new WindowsParserProcess(process, job, image, name, desktop, input, output);
        }
        catch
        {
            job?.Dispose();
            if (desktop != 0)
            {
                _ = CloseDesktop(desktop);
            }
            process?.Dispose();
            input?.Dispose();
            output?.Dispose();
            Cleanup(image);
            throw;
        }
    }

    // Apply the DACL at creation, reject an existing path and never grant access to
    // the original application directory, the system runtime or the full test output.
    private static void CreateImageDirectory(string directory, SecurityIdentifier package)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        using var owner = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(owner.User ?? throw new UnauthorizedAccessException(),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(package, FileSystemRights.ReadAndExecute,
            inherit, PropagationFlags.None, AccessControlType.Allow));
        fixed (byte* descriptor = security.GetSecurityDescriptorBinaryForm())
        {
            var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = descriptor };
            Check(CreateDirectoryW(directory, in attributes) != 0);
        }
    }

    private static void StageFrameworkParser(string executable, string image)
    {
        // For the framework-dependent pilot even the SDK may live under the runner's
        // private home directory. Accept only the shared Microsoft.NETCore.App layout.
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        if (runtime.Parent is not { Name: "Microsoft.NETCore.App", Parent: { Name: "shared", Parent: { } root } }
            || !Version.TryParse(runtime.Name, out var version) || version.Major != Environment.Version.Major)
        {
            throw new UnauthorizedAccessException();
        }
        var framework = Directory.CreateDirectory(Path.Combine(image, "shared", "Microsoft.NETCore.App", runtime.Name));
        string fxr = Path.Combine("host", "fxr", runtime.Name);
        var host = Directory.CreateDirectory(Path.Combine(image, fxr));
        Copy(Path.Combine(root.FullName, fxr, "hostfxr.dll"), host.FullName);
        foreach (var library in runtime.EnumerateFiles("*.dll"))
        {
            Copy(library.FullName, framework.FullName);
        }
        // Some framework manifests list createdump.exe as a native dependency.
        // The child-process policy still forbids executing it.
        string dumper = Path.Combine(runtime.FullName, "createdump.exe");
        if (File.Exists(dumper))
        {
            Copy(dumper, framework.FullName);
        }
        Copy(Path.Combine(runtime.FullName, "Microsoft.NETCore.App.deps.json"), framework.FullName);
        Copy(Path.Combine(runtime.FullName, "Microsoft.NETCore.App.runtimeconfig.json"), framework.FullName);
        foreach (string extension in new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" })
        {
            Copy(Path.ChangeExtension(executable, extension), image);
        }

        static void Copy(string source, string destination)
        {
            // New files inherit the image DACL. No hard links back to a trusted install.
            using var input = File.OpenRead(source);
            using var output = new FileStream(Path.Combine(destination, Path.GetFileName(source)), FileMode.CreateNew, FileAccess.Write);
            input.CopyTo(output);
        }
    }

    // The .NET apphost imports USER32 even for a console program. LPAC cannot use the
    // caller's desktop. Grant the temporary SID access only to a new, non-interactive
    // desktop. Do not change the caller's desktop, station, ACLs or integrity level.
    private static nint CreatePrivateDesktop(string name, SecurityIdentifier package)
    {
        using var owner = WindowsIdentity.GetCurrent();
        string user = owner.User?.Value ?? throw new UnauthorizedAccessException();
        const uint access = 0x87; // read/write objects, create windows and menus, no hooks or switching
        var sd = new RawSecurityDescriptor($"D:P(A;;GA;;;{user})(A;;0x00000087;;;{package.Value})S:(ML;;NW;;;LW)");
        byte[] bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        fixed (byte* descriptor = bytes)
        {
            var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = descriptor };
            nint handle = CreateDesktopW(name, 0, 0, 0, access, in attributes);
            Check(handle != 0);
            return handle;
        }
    }

    private static SafeProcessHandle Launch(string executable, string image, string desktop, nint sid, nint job, nint input, nint output)
    {
        const int count = 5;
        nuint bytes = 0;
        _ = InitializeProcThreadAttributeList(0, count, 0, ref bytes);
        Check(bytes is > 0 and <= 65536);
        nint attributes = (nint)NativeMemory.Alloc(bytes);
        try
        {
            Check(InitializeProcThreadAttributeList(attributes, count, 0, ref bytes) != 0);
            try
            {
                const nuint handleList = 0x20002, securityCapabilities = 0x20009, jobList = 0x2000D,
                    childProcessPolicy = 0x2000E, allPackagesPolicy = 0x2000F;
                var capabilities = new SecurityCapabilities { AppContainerSid = sid };
                nint* handles = stackalloc nint[] { input, output };
                uint noChildren = 1, optOutOfAllApplicationPackages = 1;
                Attribute(attributes, securityCapabilities, &capabilities, sizeof(SecurityCapabilities));
                Attribute(attributes, allPackagesPolicy, &optOutOfAllApplicationPackages, sizeof(uint));
                Attribute(attributes, childProcessPolicy, &noChildren, sizeof(uint));
                Attribute(attributes, handleList, handles, 2 * sizeof(nint));
                Attribute(attributes, jobList, &job, sizeof(nint));

                const int startWithHandles = 0x100;
                const uint unicodeEnvironment = 0x400, extendedStartupInfo = 0x80000, noWindow = 0x8000000;
                var startup = new Startup
                {
                    Size = sizeof(Startup), Attributes = attributes, Flags = startWithHandles,
                    Input = input, Output = output, Error = output,
                };
                // Any diagnostics on stdout invalidate the parser protocol. Never inherit
                // the service's stderr, standard input, command line or environment.
                string systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                // Windows rewrites the profile variables when creating an AppContainer.
                // Omitting them makes CreateProcessW fail with ERROR_ENVVAR_NOT_FOUND.
                // Supply known folders only, never copy the caller's environment block.
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string env = $"APPDATA={roaming}\0DOTNET_EnableDiagnostics=0\0DOTNET_PROCESSOR_COUNT=1\0" +
                    $"DOTNET_ROOT={image}\0DOTNET_ROOT_X64={image}\0LOCALAPPDATA={local}\0" +
                    $"SystemDrive={Path.GetPathRoot(systemRoot)?.TrimEnd('\\')}\0SystemRoot={systemRoot}\0" +
                    $"TEMP={image}\0TMP={image}\0USERPROFILE={profile}\0windir={systemRoot}\0\0";
                fixed (char* commandLine = ("\"" + executable + "\"\0").ToCharArray())
                fixed (char* environment = env)
                fixed (char* desktopName = desktop)
                {
                    startup.Desktop = desktopName;
                    if (!File.Exists(executable))
                    {
                        throw new IOException("The staged parser executable is unavailable.");
                    }
                    if (CreateProcessW(executable, commandLine, 0, 0, 1, unicodeEnvironment | extendedStartupInfo | noWindow,
                        environment, image, in startup, out var child) == 0)
                    {
                        int code = Marshal.GetLastPInvokeError();
                        throw new Win32Exception(code, $"Cannot start the isolated parser (Win32 {code}).");
                    }
                    using var thread = new SafeFileHandle(child.Thread, ownsHandle: true);
                    return new SafeProcessHandle(child.Process, ownsHandle: true);
                }
            }
            finally
            {
                DeleteProcThreadAttributeList(attributes);
            }
        }
        finally
        {
            NativeMemory.Free((void*)attributes);
        }
    }

    private static void Attribute(nint list, nuint key, void* value, int bytes) =>
        Check(UpdateProcThreadAttribute(list, 0, key, value, (nuint)bytes, 0, 0) != 0);

    private static void Check(bool success)
    {
        if (!success)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    public void Kill() => _job.Dispose();

    public bool WaitForExit(int milliseconds) => WaitForSingleObject(_process, unchecked((uint)milliseconds)) switch
    {
        0 => true,
        258 => false,
        _ => throw new Win32Exception(Marshal.GetLastPInvokeError()),
    };

    public int ExitCode
    {
        get
        {
            Check(GetExitCodeProcess(_process, out int code) != 0);
            return code;
        }
    }

    public void Dispose()
    {
        if (!_process.IsClosed)
        {
            Kill();
            _ = WaitForSingleObject(_process, 5000);
            _process.Dispose();
            try
            {
                Input.Dispose();
                Output.Dispose();
            }
            finally
            {
                _ = CloseDesktop(_desktop);
                _ = DeleteAppContainerProfile(_profile);
                Cleanup(_image);
            }
        }
    }

    private static void Cleanup(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The read-only image contains public program and runtime files only.
        }
    }

    // Win64 ABI layouts. Only fields used above are exposed.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct JobLimits
    {
        [FieldOffset(16)] internal uint Flags;
        [FieldOffset(40)] internal uint ProcessCount;
        [FieldOffset(112)] internal ulong ProcessMemory;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct SecurityAttributes
    {
        [FieldOffset(0)] internal int Length;
        [FieldOffset(8)] internal void* Descriptor;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct SecurityCapabilities
    {
        [FieldOffset(0)] internal nint AppContainerSid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 112)]
    private struct Startup
    {
        [FieldOffset(0)] internal int Size;
        [FieldOffset(16)] internal char* Desktop;
        [FieldOffset(60)] internal int Flags;
        [FieldOffset(80)] internal nint Input;
        [FieldOffset(88)] internal nint Output;
        [FieldOffset(96)] internal nint Error;
        [FieldOffset(104)] internal nint Attributes;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Child
    {
        [FieldOffset(0)] internal nint Process;
        [FieldOffset(8)] internal nint Thread;
    }

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, in SecurityAttributes attributes);

    [LibraryImport("user32.dll")]
    private static partial int CloseDesktop(nint handle);

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateAppContainerProfile(string name, string display, string description, nint capabilities,
        uint capabilityCount, out nint sid);

    [LibraryImport("userenv.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DeleteAppContainerProfile(string name);

    [LibraryImport("advapi32.dll")]
    private static partial nint FreeSid(nint sid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle CreateJobObjectW(nint attributes, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetInformationJobObject(SafeFileHandle job, int information, in JobLimits limits, int bytes);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateDirectoryW(string directory, in SecurityAttributes attributes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint bytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int UpdateProcThreadAttribute(nint list, uint flags, nuint key, void* value, nuint bytes, nint previous, nint returned);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateProcessW(string application, char* command, nint processAttributes, nint threadAttributes,
        int inherit, uint flags, char* environment, string workDirectory, in Startup startup, out Child child);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetExitCodeProcess(SafeProcessHandle process, out int code);
}
#endif
