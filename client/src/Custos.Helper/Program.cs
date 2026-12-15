using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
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

    private static async Task<int> Main(string[] args)
    {
        if (!Allowed(args, Environment.GetEnvironmentVariable("SSH_ORIGINAL_COMMAND")))
        {
            return 64;
        }

        try
        {
            if (!Native.IsRoot || !PrivateMounts())
            {
                return 78;
            }

            Directory.SetCurrentDirectory("/");
            // Also require an empty environment at launch. Tool children inherit only these two values.
            foreach (string key in Environment.GetEnvironmentVariables().Keys)
            {
                Environment.SetEnvironmentVariable(key, null);
            }
            Environment.SetEnvironmentVariable("LC_ALL", "C");
            Environment.SetEnvironmentVariable("PATH", "/usr/sbin:/usr/bin:/sbin:/bin");

            var (policy, hash) = SourcePolicy.Load(args[0]);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(policy.TimeoutSeconds));
            void Stop(PosixSignalContext context)
            {
                context.Cancel = true;
                stop.Cancel();
            }

            using var hup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop);
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
            using var output = new PipeOutput();
            await SnapshotExport.ExportAsync(policy, hash, output.Send, stop.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 75;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or ArgumentException or Win32Exception or InvalidOperationException or OverflowException)
        {
            // Paths, tool output and policy details stay on the source.
            return 74;
        }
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
