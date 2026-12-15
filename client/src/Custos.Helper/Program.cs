using System.Runtime.InteropServices;
using Custos.Core.Remote;
using Custos.Service.Platform;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace Custos.Helper;

internal static class Program
{
    // The local administrator pins the identifier in the forced command. The only input from
    // the SSH peer is the literal operation. There is deliberately no general CLI or install mode.
    internal static bool Allowed(string[] args, string? operation) => args is [var id] && id.Length == 32
        && Guid.TryParseExact(id, "N", out _) && operation == SnapshotWire.Command;

    // Only the local timer supplies this literal argv. SSH_ORIGINAL_COMMAND is never an argv
    // source. Refuse even empty SSH variables, independently of the forced key's pinned id.
    internal static bool LocalRecovery(string[] args, IEnumerable<string> environmentNames) =>
        args is ["--recover"] && !environmentNames.Any(name => name.StartsWith("SSH_", StringComparison.Ordinal));

    private static async Task<int> Main(string[] args)
    {
        int stopped = 0;
        var stage = SnapshotStatus.UnsafeEnvironment;
        try
        {
            var environment = Environment.GetEnvironmentVariables().Keys.Cast<string>();
            bool recover = LocalRecovery(args, environment);
            if (!recover && !Allowed(args, Environment.GetEnvironmentVariable("SSH_ORIGINAL_COMMAND")))
            {
                return (int)SnapshotStatus.Refused;
            }
            if (!Native.IsRoot || !PrivateMounts())
            {
                return (int)SnapshotStatus.UnsafeEnvironment;
            }

            Directory.SetCurrentDirectory("/");
            // Also require an empty environment at launch. Tool children inherit only these two values.
            foreach (string key in environment)
            {
                Environment.SetEnvironmentVariable(key, null);
            }
            Environment.SetEnvironmentVariable("LC_ALL", "C");
            Environment.SetEnvironmentVariable("PATH", "/usr/sbin:/usr/bin:/sbin:/bin");

            using var stop = new CancellationTokenSource();
            void RequestStop(SnapshotStatus reason)
            {
                if (Interlocked.CompareExchange(ref stopped, (int)reason, 0) == 0)
                {
                    stop.Cancel();
                }
            }

            void Stop(PosixSignalContext context)
            {
                context.Cancel = true;
                RequestStop(SnapshotStatus.Interrupted);
            }

            using var hup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
            using var deadline = new CancellationTokenSource();
            using var timer = deadline.Token.Register(() => RequestStop(SnapshotStatus.TimedOut));
            if (recover)
            {
                if (!Lvm.Installed)
                {
                    return (int)SnapshotStatus.Unsupported;
                }
                stage = SnapshotStatus.CleanupFailed;
                deadline.CancelAfter(TimeSpan.FromMinutes(3));
                await StrictLvmSnapshot.RecoverHelperAsync(stop.Token).ConfigureAwait(false);
                return Volatile.Read(ref stopped);
            }

            stage = SnapshotStatus.Policy;
            var (policy, hash) = SourcePolicy.Load(args[0]);
            deadline.CancelAfter(TimeSpan.FromSeconds(policy.TimeoutSeconds));
            stage = SnapshotStatus.TransferFailed;
            using var output = new PipeOutput();
            stage = SnapshotStatus.CreateFailed;
            await SnapshotExport.ExportAsync(policy, SnapshotWire.BoundHash(args[0], hash), output.Send, stop.Token).ConfigureAwait(false);
            return Volatile.Read(ref stopped);
        }
#pragma warning disable CA1031 // An unhandled exception would print private paths or tool diagnostics to the peer.
        catch (Exception error)
#pragma warning restore CA1031
        {
            return (int)StatusOf(error, stage, (SnapshotStatus)Volatile.Read(ref stopped));
        }
    }

    internal static SnapshotStatus StatusOf(Exception error, SnapshotStatus stage, SnapshotStatus stopped)
    {
        var failure = StrictLvmSnapshot.FailureOf(error);
        // A timeout or broken SSH connection must not conceal a failed release of the LV.
        if (failure == StrictLvmSnapshot.Failure.CleanupFailed)
        {
            return SnapshotStatus.CleanupFailed;
        }
        if (stopped != SnapshotStatus.Success)
        {
            return stopped;
        }
        return failure switch
        {
            StrictLvmSnapshot.Failure.UnsafeEnvironment => SnapshotStatus.UnsafeEnvironment,
            StrictLvmSnapshot.Failure.Policy => SnapshotStatus.Policy,
            StrictLvmSnapshot.Failure.SourceChanged => SnapshotStatus.SourceChanged,
            StrictLvmSnapshot.Failure.NoSpace => SnapshotStatus.NoSpace,
            StrictLvmSnapshot.Failure.InvalidSnapshot => SnapshotStatus.InvalidSnapshot,
            _ => error.Data[typeof(SnapshotStatus)] as SnapshotStatus? ?? stage,
        };
    }

    private static bool PrivateMounts()
    {
        string? current = new FileInfo("/proc/self/ns/mnt").LinkTarget;
        string? system = new FileInfo("/proc/1/ns/mnt").LinkTarget;
        return current is not null && system is not null && current != system
            && !File.ReadLines("/proc/self/mountinfo").Any(line => line.Contains(" shared:", StringComparison.Ordinal)
                || line.Contains(" master:", StringComparison.Ordinal));
    }
}
