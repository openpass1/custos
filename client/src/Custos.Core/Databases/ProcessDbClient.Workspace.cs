using System.Text;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>Local evidence for a Linux workspace. Cluster metadata stays on the executor.</summary>
public sealed record DbSocketInfo(DbServerInfo Server, string Cluster, IReadOnlyDictionary<string, string> Identities,
    bool TooMany);

public sealed partial class ProcessDbClient
{
    private void CheckSocket()
    {
        if (!OperatingSystem.IsLinux() || CustosEdition.IsLegacy || account is not null || !DbEngines.IsSqlDump(_server.Engine)
            || local is not { SocketOnly: true, Socket: { Length: > 1 } socket }
            || !socket.StartsWith('/') || socket.Contains(',') || socket.Any(char.IsControl)
            || local.RunAs is not null && local.RunUser is null || _server.Host != "localhost"
            || _server.CredentialId is not null || _server.Port is not (>= 1 and <= 65535))
        {
            throw new DbException(Messages.DbOutputInvalid);
        }
    }

    private ProcessDump LaunchSocket(string tool, List<string> args, CancellationToken token)
    {
        CheckSocket();
        // Clear inherited PGHOSTADDR/PGSERVICE, login files and injected tool options. Rebuild the
        // environment once more after PAM/runuser, which otherwise supplies the peer's home directory.
        var clean = SocketInventory.CleanEnvironment();
        return local is { RunAs: { } user, RunUser: { } runuser }
            ? ProcessDump.Start(runuser, ["-u", user, "--", "/usr/bin/env", "-i",
                .. clean.Select(kv => kv.Key + "=" + kv.Value), tool, .. args], clean, null, token, isolated: true)
            : ProcessDump.Start(tool, args, clean, null, token, isolated: true);
    }

    /// <summary>Probe a trusted, explicitly selected Unix socket. Never run pg_dumpall or list grants.</summary>
    public DbSocketInfo InspectSocket(CancellationToken cancellationToken)
    {
        CheckSocket();
        var args = IsPostgres ? PostgresConnection("postgres") : MySqlConnection();
        args.AddRange(SocketInventory.QueryArguments(IsPostgres));
        using var process = LaunchSocket(QueryTool(), args, cancellationToken);
        var bytes = new byte[SocketInventory.ByteLimit];
        int offset = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = process.Output.Read(bytes.AsSpan(offset));
            if (read == 0)
            {
                break;
            }
            offset += read;
            if (offset >= bytes.Length)
            {
                throw new DbException(Messages.DbOutputInvalid);
            }
        }
        var result = process.WaitForExit();
        cancellationToken.ThrowIfCancellationRequested();
        if (result.Code != 0)
        {
            throw new DbException(Messages.DbNoVisible);
        }
        return ReadSocketInventory(Encoding.ASCII.GetString(bytes, 0, offset), IsPostgres, Port);
    }

    internal static DbSocketInfo ReadSocketInventory(string output, bool postgres, int port)
    {
        try
        {
            var result = SocketInventory.Parse(output, postgres, port);
            return new DbSocketInfo(new DbServerInfo(result.Version, result.Databases, result.DataDir)
            {
                CaseSensitiveNames = result.CaseSensitiveNames,
            }, result.Cluster, result.Identities, result.TooMany);
        }
        catch (InvalidDataException)
        {
            throw new DbException(Messages.DbOutputInvalid);
        }
    }
}
