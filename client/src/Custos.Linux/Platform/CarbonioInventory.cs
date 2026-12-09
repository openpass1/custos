using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Custos.Service.Platform;

internal sealed record CarbonioVolume(int Id, string Type, string Path, bool Current);

internal static partial class CarbonioInventory
{
    internal static void CheckLocalServer()
    {
        const string query = "/opt/zextras/bin/zmhostname && /opt/zextras/bin/zmprov -l gas";
        string? output = ReadOutput("runuser", ["--login", "zextras", "--command", query]);
        if (output is null || !IsSingleServer(output))
        {
            throw new IOException(LinuxStrings.CliCarbonioSingleServer);
        }
    }

    internal static bool IsSingleServer(string output)
    {
        var names = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !Log4jConfigurationMessage().IsMatch(s)).Select(s => s.TrimEnd('.')).ToArray();
        return names is [var local, var registered] && Uri.CheckHostName(local) != UriHostNameType.Unknown
            && string.Equals(local, registered, StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<CarbonioVolume> ReadVolumes()
    {
        const string volumeTool = "/opt/zextras/bin/zmvolume";
        var account = Native.Account("zextras");
        if (!File.Exists(volumeTool) || account is null)
        {
            throw new IOException(LinuxStrings.CliCarbonioNoTools);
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
            throw new IOException(LinuxStrings.CliCarbonioUser);
        }

        if (ReadOutput(program, arguments) is not { } output || ParseVolumes(output) is not { } volumes)
        {
            throw new IOException(LinuxStrings.CliCarbonioVolumeError);
        }

        return volumes;
    }

    internal static SortedDictionary<string, string>? ReadPackages()
    {
        bool debian = File.Exists("/var/lib/dpkg/status") && Tool.Find("dpkg-query") is not null;
        string[] arguments = debian
            ? ["-W", "-f=${db:Status-Status}\\t${Package}\\t${Version}\\n"]
            : ["-qa", "--qf", "installed\\t%{NAME}\\t%{VERSION}-%{RELEASE}\\n"];
        return ReadOutput(debian ? "dpkg-query" : "rpm", arguments) is { } output ? ParsePackages(output) : null;
    }

    internal static string? ReadOutput(string program, string[] arguments)
    {
        try
        {
            var (code, _) = Tool.Run(program, arguments, out string output, TimeSpan.FromSeconds(30));
            return code == 0 ? output : null;
        }
        catch (Win32Exception)
        {
            // Present but not executable, or removed between discovery and start.
            return null;
        }
    }

    internal static SortedDictionary<string, string> ParsePackages(string output)
    {
        var packages = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using var lines = new StringReader(output);
        while (lines.ReadLine() is { } line)
        {
            string[] fields = line.Split('\t');
            if (fields is not ["installed", var name, { Length: > 0 } version])
            {
                continue;
            }

            if (name.StartsWith("carbonio-", StringComparison.Ordinal) || name is "service-discover-agent" or "service-discover-server"
                || name == "postgresql-server" || IsPostgresServer(name))
            {
                packages[name] = version;
            }
        }

        return packages;
    }

    private static bool IsPostgresServer(string name)
    {
        const string postgres = "postgresql";
        if (!name.StartsWith(postgres, StringComparison.Ordinal))
        {
            return false;
        }

        string suffix = name[postgres.Length..];
        string major = suffix.StartsWith('-') ? suffix[1..]
            : suffix.EndsWith("-server", StringComparison.Ordinal) ? suffix[..^7] : string.Empty;
        return int.TryParse(major, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    /// <summary>Read every record from zmvolume -l. An unrecognised or partial listing cannot describe the mailstore.</summary>
    internal static IReadOnlyList<CarbonioVolume>? ParseVolumes(string output)
    {
        var volumes = new List<CarbonioVolume>();
        var ids = new HashSet<int>();
        int id = 0;
        string? type = null, path = null;
        bool? current = null;
        using var lines = new StringReader(output);
        while (lines.ReadLine() is { } raw)
        {
            string line = raw.TrimStart();
            if (line.Length == 0 || Log4jConfigurationMessage().IsMatch(line))
            {
                continue;
            }

            int colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 0)
            {
                return null;
            }

            string value = line[(colon + 2)..];
            switch (line[..colon])
            {
                case "Volume id":
                    if ((id != 0 && !FinishVolume()) || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id)
                        || id <= 0 || !ids.Add(id))
                    {
                        return null;
                    }

                    type = path = null;
                    current = null;
                    break;
                case "type" when id > 0 && type is null && value is "primaryMessage" or "secondaryMessage" or "index":
                    type = value;
                    break;
                case "path" when id > 0 && path is null && Path.IsPathFullyQualified(value) && !value.Any(char.IsControl):
                    path = value;
                    break;
                case "current" when id > 0 && current is null && bool.TryParse(value, out bool parsed):
                    current = parsed;
                    break;
                case "name" or "compressed" when id > 0:
                    break;
                default:
                    return null;
            }
        }

        return FinishVolume() ? volumes : null;

        bool FinishVolume()
        {
            if (type is null || path is null || current is null)
            {
                return false;
            }

            volumes.Add(new CarbonioVolume(id, type, path, current.Value));
            return true;
        }
    }

    // zmvolume can print Log4j configuration lifecycle messages to stdout alongside the volume records.
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\S+ \S+ INFO (?:(?:Starting|Stopping) configuration \S+\.\.\.|Configuration \S+ (?:started|stopped)\.)$")]
    private static partial Regex Log4jConfigurationMessage();
}
