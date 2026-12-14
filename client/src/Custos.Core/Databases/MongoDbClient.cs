#if !CUSTOS_LEGACY
using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>One uncompressed mongodump archive per database. This is not a replica-set oplog backup.</summary>
internal sealed class MongoDbClient(TaskDatabaseServer server, DbAccount? account) : IDbClient
{
    public DbServerInfo Inspect(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var arguments = Connection();
        NativeDb.RequireTools(server);

        // Only constant JS reaches --eval. An unprivileged user can list the databases they may read,
        // but an "all" task must fail if listDatabases permission is missing.
        const string authenticate = "if (admin.auth(process.env.CUSTOS_MONGO_USER, process.env.CUSTOS_MONGO_PASSWORD).ok !== 1) quit(2);";
        string script = "const admin = db.getSiblingDB('admin');"
            + (account is null ? string.Empty : authenticate)
            + "const result = admin.runCommand({listDatabases:1, nameOnly:true, authorizedDatabases:"
            + (server.AllDatabases ? "false" : "true") + "});"
            + "if (result.ok !== 1) quit(2);"
            + "print(JSON.stringify({version:admin.version(),names:result.databases.map(d => d.name)}));";
        arguments.AddRange(["--quiet", "--norc", "--eval", script]);
        Dictionary<string, string>? env = account is null ? null : new()
        {
            ["CUSTOS_MONGO_USER"] = account.User,
            ["CUSTOS_MONGO_PASSWORD"] = account.Password!,
        };
        string output = NativeDb.Run(server, "mongosh", arguments, cancellationToken, env: env, query: true);
        return ReadInventory(output);
    }

    public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var arguments = Connection();
        if (!ValidName(database) || DbTools.SystemDatabases(DbEngines.MongoDb).Contains(database, StringComparer.Ordinal))
        {
            throw new DbException(Messages.DbMongoInvalidName);
        }

        return NativeDb.Stage(null, ".archive", path =>
        {
            arguments.AddRange(["--quiet", $"--db={database}", $"--archive={path}"]);
            string? config = null;
            try
            {
                if (account is not null)
                {
                    // Database Tools 100.3+. The short-lived YAML file is inside Stage's private directory.
                    // JSON string escaping keeps newlines, quotes and YAML syntax inside one scalar.
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                    if (!OperatingSystem.IsWindows())
                    {
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }

                    string filename = path + ".yaml";
                    using var file = new FileStream(filename, options);
                    config = filename;
                    using var writer = new StreamWriter(file);
                    writer.Write("password: ");
                    writer.WriteLine(JsonSerializer.Serialize(account.Password));
                    arguments.AddRange([$"--username={account.User}", "--authenticationDatabase=admin", $"--config={filename}"]);
                }

                NativeDb.Run(server, "mongodump", arguments, cancellationToken);
            }
            finally
            {
                if (config is not null)
                {
                    File.Delete(config);
                }
            }

            CheckArchive(path);
        }, cancellationToken);
    }

    private List<string> Connection()
    {
        if (account is not null && (string.IsNullOrWhiteSpace(account.User) || account.User.Any(char.IsControl)
            || string.IsNullOrEmpty(account.Password) || account.Password.Contains('\0', StringComparison.Ordinal)))
        {
            throw new DbException(Messages.DbAccountMissing);
        }

        string host = NativeDb.Host(server);
        if (host.Contains(':', StringComparison.Ordinal))
        {
            host = $"[{host}]";
        }

        int port = server.Port ?? DbEngines.DefaultPort(DbEngines.MongoDb);
        return [$"--host={host}", $"--port={port.ToString(CultureInfo.InvariantCulture)}"];
    }

    private static readonly SearchValues<char> InvalidNameChars = SearchValues.Create("/\\. \"$");

    private static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name)
        && !name.Any(char.IsControl) && !name.AsSpan().ContainsAny(InvalidNameChars) && Encoding.UTF8.GetByteCount(name) < 64;

    private static DbServerInfo ReadInventory(string output)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            var root = json.RootElement;
            if (root.GetProperty("version").GetString() is { Length: > 0 } version)
            {
                List<string> names = [];
                foreach (var item in root.GetProperty("names").EnumerateArray())
                {
                    string? name = item.GetString();
                    if (name is null || !ValidName(name))
                    {
                        throw new DbException(Messages.DbMongoInvalidName);
                    }

                    names.Add(name);
                }

                return new DbServerInfo(version, names, null) { CaseSensitiveNames = true };
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // Diagnostics may contain credentials. Never include a shell transcript in a task report.
        }

        throw new DbException(Messages.Format(Messages.DbNativeBadResponse, DbTools.ExeName("mongosh")));
    }

    // mongodb/mongo-tools/common/archive/spec.md. A vanished database can produce a successful
    // empty dump (header followed immediately by the terminator). Require collection metadata.
    private static void CheckArchive(string path)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (file.Length < 18 || reader.ReadUInt32() != 0x8199e26d)
        {
            throw new DbException(Messages.DbMongoArchiveInvalid);
        }

        long header = reader.ReadInt32();
        if (header < 5 || header > file.Length - 13)
        {
            throw new DbException(Messages.DbMongoArchiveInvalid);
        }

        file.Position = 4 + header;
        long metadata = reader.ReadInt32();
        file.Position = file.Length - 4;
        if (metadata < 5 || metadata > file.Length - header - 8 || reader.ReadUInt32() != uint.MaxValue)
        {
            throw new DbException(Messages.DbMongoArchiveInvalid);
        }
    }
}
#endif
