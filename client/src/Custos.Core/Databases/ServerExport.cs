#if !CUSTOS_LEGACY
using System.Text;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>SQL Server and Oracle write a single native file into the agent's staging directory.</summary>
internal static class ServerExport
{
    // Both clients have connection-string grammars beyond a plain TCP endpoint. Don't let a host
    // supply credentials, a different port or service, or new lines in a SQL*Plus CONNECT statement.
    internal static (string Host, int Port) Endpoint(TaskDatabaseServer server)
    {
        string host = NativeDb.Host(server);
        int port = server.Port ?? DbEngines.DefaultPort(server.Engine);
        return (host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host, port);
    }

    internal static string StagingFolder(TaskDatabaseServer server) =>
        server.BackupDirectory is { Length: > 0 } dir && Path.IsPathFullyQualified(dir) && Directory.Exists(dir)
            ? dir : throw new DbException(Messages.DbStageDirectory);

    // An exit code alone may mean EOF before the last command, or commands ignored by the shell.
    // Never echo raw tool output, which could contain a failed CONNECT statement.
    internal static string[] Confirm(string output, string tool)
    {
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || lines[^1] != "CUSTOS_DONE")
        {
            throw InvalidReply(tool);
        }

        return lines[..^1];
    }

    // Hex keeps line breaks, padding, the console code page and localized headings out of names.
    internal static DbServerInfo ReadInventory(string output, string tool, Encoding encoding)
    {
        string[] lines = Confirm(output, tool);
        if (lines.Length == 0 || !lines[0].StartsWith("V:", StringComparison.Ordinal) || lines[0].Length < 3)
        {
            throw InvalidReply(tool);
        }

        List<string> names = [];
        foreach (string row in lines.Skip(1))
        {
            if (!row.StartsWith("D:", StringComparison.Ordinal) || row.Length == 2)
            {
                throw InvalidReply(tool);
            }

            try
            {
                names.Add(encoding.GetString(Convert.FromHexString(row.AsSpan(2))));
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
            {
                throw InvalidReply(tool);
            }
        }

        return new DbServerInfo(lines[0][2..], names, null) { CaseSensitiveNames = true };
    }

    private static DbException InvalidReply(string tool) =>
        new(Messages.Format(Messages.DbNativeBadResponse, DbTools.ExeName(tool)));
}
#endif
