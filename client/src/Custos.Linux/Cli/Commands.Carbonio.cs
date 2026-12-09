using System.ComponentModel;
using System.Runtime.InteropServices;
using Custos.Core.Text;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static async Task<int> CarbonioAsync(string[] args)
    {
        if (args is [] or ["help" or "--help" or "-h"] or ["inspect" or "check" or "backup", "--help" or "-h"])
        {
            return Done(LinuxStrings.CliCarbonioHelp);
        }

        if (args is ["check"])
        {
            return await CarbonioBackupAsync(null, false).ConfigureAwait(false);
        }

        if (args is ["backup", "--output", _] or ["backup", "--output", _, "--replace"])
        {
            return await CarbonioBackupAsync(args[2], args.Length == 4).ConfigureAwait(false);
        }

        if (args is not ["inspect"])
        {
            return Fail(LinuxStrings.CliCarbonioHelp);
        }

        Console.WriteLine(MachineInfo.OsDescription());
        var packages = CarbonioInventory.ReadPackages();
        Console.WriteLine(LinuxStrings.CliCarbonioPackages);
        if (packages is not { Count: > 0 })
        {
            Console.WriteLine(packages is null ? LinuxStrings.CliCarbonioPackageError : LinuxStrings.CliCarbonioNoPackages);
        }
        else
        {
            foreach (var (name, version) in packages)
            {
                Console.WriteLine($"  {name}  {version}");
            }
        }

        IReadOnlyList<CarbonioVolume> volumes;
        try
        {
            volumes = CarbonioInventory.ReadVolumes();
        }
        catch (IOException ex)
        {
            return Incomplete(ex.Message);
        }

        bool located = WriteVolumes(volumes, MountTable.Read(), Console.Out);
        return located && packages?.Keys.Any(k => k.StartsWith("carbonio-", StringComparison.Ordinal)) == true ? 0 : 2;
    }

    private static async Task<int> CarbonioBackupAsync(string? output, bool replace)
    {
        if (!Native.IsRoot)
        {
            return Incomplete(LinuxStrings.CliCarbonioRoot);
        }

        using var stop = new CancellationTokenSource();
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
        try
        {
            foreach (string tool in new[] { "tar", "gzip", "lvs", "lvcreate", "lvremove", "mount", "umount" })
            {
                if (Tool.Find(tool) is null)
                {
                    return Incomplete(LinuxStrings.Format(LinuxStrings.ReasonToolMissing, tool));
                }
            }

            Console.WriteLine(LinuxStrings.CliCarbonioSources);
            var plan = CarbonioBackupPlan.Discover(Console.Out, checkSpace: output is null);
            var part = plan.Source;
            var volume = part.Volume!;
            Console.WriteLine(LinuxStrings.Format(LinuxStrings.CliCarbonioPlan, volume.FullName, part.Mount.FileSystem,
                Sizes.Format(volume.GroupFree), Sizes.Format(part.Extents * volume.ExtentSize)));
            if (output is null)
            {
                return 0;
            }

            string path = plan.Output(output, replace);
            await CarbonioLvmSnapshot.CaptureAsync(volume, 0, part.Mount.FileSystem, plan.ArchivePaths, path, stop.Token, replace, snapshot => plan.ConfirmLayout(snapshot, stop.Token))
                .ConfigureAwait(false);
            return Done(LinuxStrings.Format(LinuxStrings.CliCarbonioSaved, path));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return Fail(LinuxStrings.CliCarbonioCancelled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return output is null ? Incomplete(ex.Message) : Fail(ex.Message);
        }

        void Cancel(PosixSignalContext signal)
        {
            signal.Cancel = true;
            stop.Cancel();
        }
    }

    internal static bool WriteVolumes(IReadOnlyList<CarbonioVolume> volumes, MountTable mounts, TextWriter output)
    {
        bool located = true;
        output.WriteLine(LinuxStrings.CliCarbonioVolumes);
        foreach (var volume in volumes)
        {
            string status = volume.Current ? LinuxStrings.CliCarbonioCurrent : LinuxStrings.CliCarbonioPrevious;
            output.WriteLine($"  #{volume.Id} {volume.Type} ({status})  {volume.Path}");
            var mount = Directory.Exists(volume.Path) ? mounts.Of(Native.ResolvePath(volume.Path)) : null;
            if (mount is null)
            {
                output.WriteLine("    " + LinuxStrings.CliCarbonioMissingPath);
                located = false;
            }
            else
            {
                string device = mount.Source.StartsWith("/dev/", StringComparison.Ordinal) ? ", " + mount.Source : string.Empty;
                output.WriteLine($"    {mount.MountPoint} ({mount.FileSystem}{device})");
            }
        }

        return located;
    }

    private static int Incomplete(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
