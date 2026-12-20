using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Custos.Core.Databases;
using Custos.Core.Ipc;
using Custos.Core.Model;

namespace Custos.Service.Platform;

/// <summary>
/// "Find" in the database server dialog on macOS (section 6.2): the running server candidates with
/// the port they listen on (from lsof), then the folders of programs of Homebrew, MAMP, Postgres.app and the
/// installers of MySQL and PostgreSQL.
/// </summary>
internal static partial class DbFinder
{
    /// <summary>Where the programs usually are; each is searched a few levels down (like Program Files on Windows).</summary>
    private static readonly string[] Roots =
    [
        "/opt/homebrew/opt", "/opt/homebrew/Cellar", "/usr/local/opt", "/usr/local/Cellar", "/usr/local",
        "/Applications/MAMP/Library", "/Applications/Postgres.app/Contents/Versions", "/Library/PostgreSQL", "/opt/local",
    ];

    public static DbFindResult Find(CancellationToken cancellationToken = default)
    {
        var result = new DbFindResult();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, engine) in DbServerFinder.ServerProcesses)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? folder = ProgramFolder(process);
                    if (folder is null)
                    {
                        continue;
                    }

                    var endpoint = Listening(process.Id, engine);
                    if (endpoint is null && !DbEngines.IsMySqlFamily(engine))
                    {
                        continue;
                    }

                    var described = DbServerFinder.Describe(folder, engine);
                    int actualPort = endpoint?.Port ?? DbEngines.DefaultPort(engine);
                    string actualHost = endpoint?.Host ?? "127.0.0.1";
                    if (!seen.Add(engine + "|" + folder + "|" + actualHost + "|" + actualPort))
                    {
                        continue;
                    }

                    result.Servers.Add(new DbCandidate
                    {
                        Engine = described?.Engine ?? engine,
                        BinDir = folder,
                        Version = described?.Version ?? DbServerFinder.FolderVersion(folder),
                        Host = actualHost,
                        Port = actualPort,
                        Running = true,
                    });
                }
            }
        }

        DbServerFinder.AddInstallations(result, DbServerFinder.Scan(Roots.Where(Directory.Exists), cancellationToken));
        return result;
    }

    private static string? ProgramFolder(Process process)
    {
        try
        {
            return process.MainModule?.FileName is { } path ? Path.GetDirectoryName(path) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The address and TCP port a process listens on, from <c>lsof</c>.</summary>
    private static (string Host, int Port)? Listening(int pid, string engine)
    {
        try
        {
            var (code, output) = Tool.Run("/usr/sbin/lsof", ["-nP", "-a", "-p", pid.ToString(CultureInfo.InvariantCulture), "-iTCP", "-sTCP:LISTEN", "-Fn"], TimeSpan.FromSeconds(10));
            if (code != 0)
            {
                return null;
            }

            var sockets = new List<(string Host, int Port)>();
            foreach (string line in output.Split('\n'))
            {
                // "n127.0.0.1:3306", "n*:5432", "n[::1]:5432"
                var match = ListenLine().Match(line.Trim());
                if (match.Success && int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int port))
                {
                    string address = match.Groups[1].Value.Trim('[', ']');
                    sockets.Add((address is "*" or "0.0.0.0" or "::" ? "127.0.0.1" : address, port));
                }
            }

            return DbServerFinder.Listener(engine, sockets);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^n(.+):(\d+)$")]
    private static partial Regex ListenLine();
}
