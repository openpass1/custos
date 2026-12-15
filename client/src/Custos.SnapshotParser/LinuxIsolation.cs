using System.Globalization;
using System.Runtime.InteropServices;

namespace Custos.SnapshotParser;

/// <summary>Install once, after loading the runtime and opening the two anonymous pipes.
/// The filter applies to every runtime thread before the parser reads its first byte.</summary>
internal static unsafe partial class LinuxIsolation
{
    private const uint Deny = 0x00050001; // SECCOMP_RET_ERRNO | EPERM
    private const uint Allow = 0x7fff0000;
    private const ushort Load = 0x20; // BPF_LD | BPF_W | BPF_ABS
    private const ushort Equal = 0x15; // BPF_JMP | BPF_JEQ | BPF_K
    private const ushort Return = 0x06;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Instruction(ushort code, byte yes, byte no, uint value)
    {
        private readonly ushort _code = code;
        private readonly byte _yes = yes;
        private readonly byte _no = no;
        private readonly uint _value = value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Filter(ushort length, Instruction* instructions)
    {
        private readonly ushort _length = length;
        private readonly Instruction* _instructions = instructions;
    }

    internal static void Enter()
    {
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException();
        }
        bool arm = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => false,
            Architecture.Arm64 => true,
            _ => throw new PlatformNotSupportedException(),
        };

        var rules = new List<Instruction>
        {
            new(Load, 0, 0, 4), // seccomp_data.arch
            new(Equal, 1, 0, arm ? 0xc00000b7u : 0xc000003eu),
            new(Return, 0, 0, Deny),
            new(Load, 0, 0, 0), // seccomp_data.nr
        };

        // Console.OpenStandard* duplicates the handles. Include only duplicates of the
        // specific pipes, never other descriptors inherited from the launcher or runtime.
        string input = Pipe(0);
        string output = Pipe(1);
        var readers = new List<uint> { 0 };
        var writers = new List<uint> { 1 };
        var mappings = new List<uint> { uint.MaxValue }; // mmap(..., -1, ...) for anonymous memory
        foreach (string path in Directory.EnumerateFiles("/proc/self/fd"))
        {
            uint fd = uint.Parse(Path.GetFileName(path), CultureInfo.InvariantCulture);
            if (fd < 3)
            {
                continue;
            }
            string? target = new FileInfo(path).LinkTarget;
            if (target == input)
            {
                readers.Add(fd);
            }
            else if (target == output)
            {
                writers.Add(fd);
            }
            else if (target == "/memfd:doublemapper (deleted)")
            {
                // CoreCLR maps code via its own pre-created anonymous JIT backing store.
                mappings.Add(fd);
            }
        }

        WithArgument(arm ? 63u : 0u, 0, readers); // read
        WithArgument(arm ? 64u : 1u, 0, writers); // write
        WithArgument(arm ? 222u : 9u, 4, mappings); // mmap
        WithArgument(arm ? 131u : 234u, 0, [(uint)Environment.ProcessId]); // tgkill for GC suspension

        // Linux UAPI syscall numbers, x86_64 and asm-generic (AArch64).
        Permit(3, 57);     // close
        Permit(10, 226);   // mprotect
        Permit(11, 215);   // munmap
        Permit(12, 214);   // brk
        Permit(13, 134);   // rt_sigaction
        Permit(14, 135);   // rt_sigprocmask
        Permit(15, 139);   // rt_sigreturn
        Permit(24, 124);   // sched_yield
        Permit(25, 216);   // mremap
        Permit(28, 233);   // madvise
        Permit(35, 101);   // nanosleep
        Permit(39, 172);   // getpid
        Permit(60, 93);    // exit
        Permit(96, 169);   // gettimeofday
        Permit(98, 165);   // getrusage
        Permit(131, 132);  // sigaltstack
        Permit(186, 178);  // gettid
        Permit(202, 98);   // futex
        Permit(219, 128);  // restart_syscall
        Permit(228, 113);  // clock_gettime
        Permit(229, 114);  // clock_getres
        Permit(230, 115);  // clock_nanosleep
        Permit(231, 94);   // exit_group
        Permit(309, 168);  // getcpu
        Permit(318, 278);  // getrandom
        Permit(324, 283);  // membarrier
        rules.Add(new(Return, 0, 0, Deny));

        const int setDumpable = 4;
        const int setNoNewPrivileges = 38;
        const uint setModeFilter = 1;
        const uint synchronizeThreads = 1;
        fixed (Instruction* code = CollectionsMarshal.AsSpan(rules))
        {
            var filter = new Filter(checked((ushort)rules.Count), code);
            // A positive TSYNC result identifies an unsynchronized thread and must fail too.
            if (Prctl(setDumpable, 0, 0, 0, 0) != 0 || Prctl(setNoNewPrivileges, 1, 0, 0, 0) != 0
                || Seccomp(arm ? 277 : 317, setModeFilter, synchronizeThreads, &filter) != 0)
            {
                throw new UnauthorizedAccessException();
            }
        }

        void Permit(uint x64Number, uint arm64Number)
        {
            rules.Add(new(Equal, 0, 1, arm ? arm64Number : x64Number));
            rules.Add(new(Return, 0, 0, Allow));
        }

        void WithArgument(uint number, uint index, List<uint> permitted)
        {
            rules.Add(new(Equal, 0, checked((byte)(2 + permitted.Count * 2)), number));
            // seccomp_data.args contains 64-bit slots. FDs and process IDs are 32-bit.
            rules.Add(new(Load, 0, 0, 16 + index * 8));
            foreach (uint value in permitted)
            {
                rules.Add(new(Equal, 0, 1, value));
                rules.Add(new(Return, 0, 0, Allow));
            }
            rules.Add(new(Return, 0, 0, Deny));
        }
    }

    private static string Pipe(int fd)
    {
        string? link = new FileInfo("/proc/self/fd/" + fd.ToString(CultureInfo.InvariantCulture)).LinkTarget;
        return link is not null && link.StartsWith("pipe:[", StringComparison.Ordinal)
            ? link : throw new UnauthorizedAccessException();
    }

    [LibraryImport("libc", EntryPoint = "prctl")]
    private static partial int Prctl(int operation, nuint arg, nuint unused1, nuint unused2, nuint unused3);

    [LibraryImport("libc", EntryPoint = "syscall")]
    private static partial nint Seccomp(nint syscallNumber, nuint operation, nuint flags, Filter* filter);
}
