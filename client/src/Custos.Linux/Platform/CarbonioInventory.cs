using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Custos.Service.Platform;

internal sealed record CarbonioVolume(int Id, string Type, string Path, bool Current);

internal static partial class CarbonioInventory
{
    internal static string CheckLocalServer(CancellationToken token = default)
    {
        string? hostname = RunAsZextras("zmhostname", [], token);
        string? servers = RunAsZextras("zmprov", ["-l", "gas"], token);
        if (hostname is null || servers is null || Names(hostname) is not [var name]
            || !IsSingleServer(hostname + "\n" + servers))
        {
            throw new IOException(LinuxStrings.CliCarbonioSingleServer);
        }

        return name.ToLowerInvariant();
    }

    private static string[] Names(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !Log4jConfigurationMessage().IsMatch(s)).Select(s => s.TrimEnd('.')).ToArray();

    internal static bool IsSingleServer(string output) =>
        Names(output) is [var local, var registered] && Uri.CheckHostName(local) != UriHostNameType.Unknown
            && string.Equals(local, registered, StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<CarbonioVolume> ReadVolumes(CancellationToken token = default)
    {
        if (RunAsZextras("zmvolume", ["-l"], token) is not { } output || ParseVolumes(output) is not { } volumes)
        {
            throw new IOException(LinuxStrings.CliCarbonioVolumeError);
        }

        return volumes;
    }

    // The vendor tools can be owned by zextras. Drop privileges before opening any vendor executable.
    // Avoid a login shell, its startup files and any interpolation of data into shell commands.
    internal static string? RunAsZextras(string program, string[] arguments, CancellationToken token)
    {
        string path = "/opt/zextras/bin/" + program;
        if (!File.Exists(path) || Native.Account("zextras") is not { Uid: > 0 } account)
        {
            throw new IOException(LinuxStrings.CliCarbonioNoTools);
        }

        if (Native.IsRoot)
        {
            return ReadOutput("runuser", ["--user", "zextras", "--", "/usr/bin/env", "-i", $"HOME={account.Home}",
                "USER=zextras", "LOGNAME=zextras", "LC_ALL=C.UTF-8",
                "PATH=/opt/zextras/bin:/opt/zextras/common/bin:/usr/bin:/bin", path, .. arguments], token);
        }

        return Native.geteuid() == account.Uid ? ReadOutput(path, arguments, token)
            : throw new IOException(LinuxStrings.CliCarbonioUser);
    }

    internal static SortedDictionary<string, string>? ReadPackages(CancellationToken token = default)
    {
        bool debian = File.Exists("/var/lib/dpkg/status") && Tool.Find("dpkg-query") is not null;
        string[] arguments = debian
            ? ["-W", "-f=${db:Status-Status}\\t${Package}\\t${Version}\\n"]
            : ["-qa", "--qf", "installed\\t%{NAME}\\t%{VERSION}-%{RELEASE}\\n"];
        try
        {
            return ReadOutput(debian ? "dpkg-query" : "rpm", arguments, token) is { } output ? ParsePackages(output) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static string? ReadOutput(string program, string[] arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Tool.Find(program) is not { } path)
        {
            return null;
        }

        if (Native.IsRoot)
        {
            path = Native.ResolvePath(path);
            if (!IsSystemExecutable(path))
            {
                return null;
            }
        }

        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = "/",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false, true),
        };
        start.Environment.Clear();
        start.Environment["LC_ALL"] = "C";
        start.Environment["PATH"] = "/usr/sbin:/usr/bin:/sbin:/bin";
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var process = Process.Start(start) ?? throw new IOException("Could not start Carbonio inventory.");
            process.StandardInput.Close();
            try
            {
                // Never echo diagnostics from a program that can read credentials.
                var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
                var output = ReadListingAsync(process.StandardOutput, limit.Token).GetAwaiter().GetResult();
                process.WaitForExitAsync(limit.Token).GetAwaiter().GetResult();
                errors.GetAwaiter().GetResult();
                return process.ExitCode == 0 ? output : null;
            }
            finally
            {
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException)
                    {
                        // The process has just exited.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or DecoderFallbackException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<string> ReadListingAsync(StreamReader reader, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (result.Length + read > 4 * 1024 * 1024)
            {
                throw new IOException("The Carbonio inventory is too large to validate.");
            }

            result.Append(buffer, 0, read);
        }

        return result.ToString();
    }

    internal static bool IsSystemExecutable(string path)
    {
        string real = Native.ResolvePath(path);
        if (!File.Exists(real) || !Native.IsRegularFile(real))
        {
            return false;
        }

        // Check the installed executable as well as each directory that could replace it.
        for (string? item = real; item is not null; item = Path.GetDirectoryName(item))
        {
            if (Native.Stat(item) is not { Uid: 0, Mode: var mode } || (mode & 0x12) != 0)
            {
                return false;
            }
        }

        return true;
    }

    internal static string ReadFile(string path, int limit)
    {
        // Pin a regular inode before opening it. In particular, never block on a FIFO in a
        // directory owned by one of the service accounts, or follow a replaced config link.
        using var file = Native.open(path, Native.PathOnly | Native.NoFollow | Native.CloseOnExec);
        using var stream = Native.OpenRegularFile(file, 4096);
        if (stream.Length > limit)
        {
            throw new IOException("Carbonio metadata exceeds its size limit.");
        }

        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
        {
            throw new IOException("Carbonio metadata changed during discovery.");
        }

        return new UTF8Encoding(false, true).GetString(bytes);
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
                if (name.Any(char.IsControl) || version.Any(char.IsControl) || !packages.TryAdd(name, version))
                {
                    throw new IOException("Ambiguous Carbonio package inventory.");
                }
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
