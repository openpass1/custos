using System.ComponentModel;
using Custos.Core.Text;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    // Local, read-only inventory. It neither contacts the agent nor approves a backup layout.
    private static int InspectCarbonio()
    {
        Console.WriteLine(Terminal(MachineInfo.OsDescription()));
        var mounts = MountTable.Read();
        bool root = InspectCarbonioRoot(mounts);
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
                Console.WriteLine($"  {Terminal(name)}  {Terminal(version)}");
            }
        }

        IReadOnlyList<CarbonioVolume> volumes;
        try
        {
            volumes = CarbonioInventory.ReadVolumes();
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine(Terminal(ex.Message));
            return 2;
        }

        bool located = WriteVolumes(volumes, mounts, Console.Out);
        return root && located && packages?.Keys.Any(k => k.StartsWith("carbonio-", StringComparison.Ordinal)) == true ? 0 : 2;
    }

    // Explicitly opt in to querying local services, even when the VG has no free extents.
    // The short report contains stage names and counts only, never paths, hosts or client output.
    private static int CheckCarbonioLayout()
    {
        if (!Native.IsRoot)
        {
            return Fail(LinuxStrings.CliCarbonioRoot);
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            var plan = CarbonioBackupPlan.Discover(Console.Out, checkSpace: false, limit.Token);
            if (!plan.Source.CanSnapshot)
            {
                Console.WriteLine(LinuxStrings.CliCarbonioReserve);
                return 2;
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception
            or OperationCanceledException)
        {
            Console.Error.WriteLine(ex switch
            {
                CarbonioPostgresBindingException => LinuxStrings.AppStrictPostgresError,
                CarbonioDatabaseException => LinuxStrings.AppStrictDatabaseError,
                OperationCanceledException => LinuxStrings.AnalyzeTimeout,
                _ => LinuxStrings.AppStrictInventoryError,
            });
            return 2;
        }
    }

    private static bool InspectCarbonioRoot(MountTable mounts)
    {
        if (!Native.IsRoot)
        {
            Console.WriteLine(LinuxStrings.CliCarbonioRoot);
            return false;
        }

        try
        {
            var volumes = Lvm.List(out string? problem, timeout: TimeSpan.FromSeconds(30));
            if (problem is null && Lvm.Installed)
            {
                return WriteRootVolume(mounts, volumes, Console.Out);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // Still report packages and all detected mailstore volumes when lvs is inaccessible.
        }
        Console.WriteLine(LinuxStrings.CliCarbonioLvmError);
        return false;
    }

    internal static bool WriteRootVolume(MountTable mounts, IReadOnlyList<LogicalVolume> volumes, TextWriter output)
    {
        if (mounts.At("/") is not { } root || Lvm.Find(volumes, root) is not { } volume)
        {
            output.WriteLine(LinuxStrings.CliCarbonioRootFs);
            return false;
        }

        // Use the real planner's COW estimate, including extent rounding and the minimum reserve.
        // Do not run full discovery, connect to databases, recover stale snapshots or create one.
        VolumePart part;
        try
        {
            part = CarbonioBackupPlan.SelectVolume([], mounts, volumes, null, checkSpace: false);
        }
        catch (IOException ex)
        {
            output.WriteLine(Terminal(ex.Message));
            return false;
        }

        output.WriteLine(LinuxStrings.Format(LinuxStrings.CliCarbonioPlan, Terminal(volume.FullName), Terminal(root.FileSystem),
            Sizes.Format(volume.GroupFree), Sizes.Format(part.Extents * volume.ExtentSize)));
        if (part.Problem is { } problem)
        {
            output.WriteLine(Terminal(problem));
            output.WriteLine(LinuxStrings.CliCarbonioReserve);
            return false;
        }
        return true;
    }

    internal static bool WriteVolumes(IReadOnlyList<CarbonioVolume> volumes, MountTable mounts, TextWriter output)
    {
        bool located = true;
        output.WriteLine(LinuxStrings.CliCarbonioVolumes);
        foreach (var volume in volumes)
        {
            string status = volume.Current ? LinuxStrings.CliCarbonioCurrent : LinuxStrings.CliCarbonioPrevious;
            output.WriteLine($"  #{volume.Id} {Terminal(volume.Type)} ({status})  {Terminal(volume.Path)}");
            string? path = Directory.Exists(volume.Path) ? Native.ResolvePath(volume.Path) : null;
            if (path is null || mounts.Of(path) is not { } mount)
            {
                output.WriteLine("    " + LinuxStrings.CliCarbonioMissingPath);
                located = false;
            }
            else
            {
                string device = mount.Source.StartsWith("/dev/", StringComparison.Ordinal) ? ", " + Terminal(mount.Source) : string.Empty;
                output.WriteLine($"    {Terminal(mount.MountPoint)} ({Terminal(mount.FileSystem)}{device})");
                if (mounts.At("/") is { } root && (mount != root || mounts.Below(path).Any()))
                {
                    output.WriteLine("    " + LinuxStrings.Format(LinuxStrings.CliCarbonioOtherMount, Terminal(volume.Path)));
                    located = false;
                }
            }
        }

        return located;
    }
}
