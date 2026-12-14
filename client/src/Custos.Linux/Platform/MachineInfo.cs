using System.Runtime.InteropServices;

namespace Custos.Service.Platform;

/// <summary>What the agent tells the monitoring server about this computer (A.3, A.4).</summary>
internal static class MachineInfo
{
    private const string OsReleaseFile = "/etc/os-release";

    /// <summary>The id of the installation (/etc/machine-id): stays the same until the system is installed anew.</summary>
    public static string MachineGuid()
    {
        foreach (string file in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            try
            {
                if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } id)
                {
                    return id;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next one.
            }
        }

        return "unknown";
    }

    /// <summary>The running service identifies the package. A separate service can also have the system GUI alongside it.</summary>
    internal static string LinuxClient(bool packageManaged, Func<string, bool> exists)
    {
        if (packageManaged)
        {
            return "desktop";
        }

        return exists("/usr/lib/custos-desktop/gui/custos-gui") || exists("/usr/libexec/custos-desktop/gui/custos-gui")
            ? "cli_gui" : "cli";
    }

    /// <summary>"Linux: Ubuntu Server 24.04.3 LTS (x64)". Retain the distribution and architecture for older monitors.</summary>
    public static string OsDescription() => DescribeOs(ReadOsRelease(OsReleaseFile), "/var/lib/dpkg/status");

    internal static string DescribeOs(Dictionary<string, string> release, string packageStatus)
    {
        const string ubuntu = "Ubuntu ";
        string name = release.GetValueOrDefault("PRETTY_NAME") ?? RuntimeInformation.OSDescription;
        if (release.GetValueOrDefault("ID") == "ubuntu" && name.StartsWith(ubuntu, StringComparison.Ordinal)
            && name.Length > ubuntu.Length && char.IsAsciiDigit(name[ubuntu.Length]))
        {
            string? variant = (release.GetValueOrDefault("VARIANT_ID") ?? release.GetValueOrDefault("VARIANT"))?.ToLowerInvariant() switch
            {
                "server" or "ubuntu server" => "Server",
                "desktop" or "ubuntu desktop" => "Desktop",
                null or "" => UbuntuVariant(packageStatus),
                _ => null,
            };
            if (variant is not null)
            {
                name = $"{ubuntu}{variant} {name[ubuntu.Length..]}";
            }
        }

        string arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        return name.Contains("Linux", StringComparison.OrdinalIgnoreCase) ? $"{name} ({arch})" : $"Linux: {name} ({arch})";
    }

    // Most Ubuntu releases omit VARIANT_ID. Only infer the variant from unambiguous installed
    // metapackages, never from a graphical session, SSH access or the CUSTOS installation.
    private static string? UbuntuVariant(string packageStatus)
    {
        bool server = false, desktop = false;
        try
        {
            string? package = null;
            foreach (string line in File.ReadLines(packageStatus))
            {
                if (line.StartsWith("Package: ", StringComparison.Ordinal))
                {
                    package = line["Package: ".Length..];
                }
                else if (line.Length == 0)
                {
                    package = null;
                }
                else if (line is "Status: install ok installed" or "Status: hold ok installed")
                {
                    server |= package is "ubuntu-server" or "ubuntu-server-minimal";
                    desktop |= package is "ubuntu-desktop" or "ubuntu-desktop-minimal";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return server == desktop ? null : server ? "Server" : "Desktop";
    }

    /// <summary>The time zone of the computer as an IANA name ("Europe/Moscow"), as the server wants it.</summary>
    public static string TimeZone()
    {
        var local = TimeZoneInfo.Local;
        return local.HasIanaId && local.Id != "Local" ? local.Id : "UTC";
    }

    /// <summary>The fields of /etc/os-release (KEY="value" lines).</summary>
    internal static Dictionary<string, string> ReadOsRelease(string file)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(file))
            {
                return values;
            }

            foreach (string line in File.ReadLines(file))
            {
                int equals = line.IndexOf('=', StringComparison.Ordinal);
                if (equals <= 0 || line.StartsWith('#'))
                {
                    continue;
                }

                string value = line[(equals + 1)..].Trim();
                if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
                {
                    value = value[1..^1];
                }

                values[line[..equals].Trim()] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty list.
        }

        return values;
    }
}
