using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static int Carbonio(string[] args)
    {
        if (args is [] or ["help" or "--help" or "-h"] or ["inspect", "--help" or "-h"])
        {
            return Done(LinuxStrings.CliCarbonioHelp);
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

        const string volumeTool = "/opt/zextras/bin/zmvolume";
        var account = Native.Account("zextras");
        if (!File.Exists(volumeTool) || account is null)
        {
            return Incomplete(LinuxStrings.CliCarbonioNoTools);
        }

        string program = volumeTool;
        string[] arguments = ["-l"];
        if (Native.IsRoot)
        {
            program = "runuser";
            arguments = ["--login", "--command", volumeTool + " -l", "zextras"];
        }
        else if (Native.geteuid() != account.Uid)
        {
            return Incomplete(LinuxStrings.CliCarbonioUser);
        }

        if (CarbonioInventory.ReadOutput(program, arguments) is not { } output || CarbonioInventory.ParseVolumes(output) is not { } volumes)
        {
            return Incomplete(LinuxStrings.CliCarbonioVolumeError);
        }

        bool located = WriteVolumes(volumes, MountTable.Read(), Console.Out);
        return located && packages?.Keys.Any(k => k.StartsWith("carbonio-", StringComparison.Ordinal)) == true ? 0 : 2;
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
