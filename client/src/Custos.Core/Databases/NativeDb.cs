#if !CUSTOS_LEGACY
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>Native utilities write to disk. Never expose a partial file or log tool output containing credentials.</summary>
internal static class NativeDb
{
    internal static string Host(TaskDatabaseServer server)
    {
        string host = server.Host;
        if (server.Port is < 1 or > 65535 || string.IsNullOrEmpty(host)
            || !host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '[' or ']' or ':'))
        {
            throw new DbException(Messages.DbNativeBadHost);
        }

        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        if (host.Contains(':', StringComparison.Ordinal))
        {
            return !host.Contains('[', StringComparison.Ordinal) && IPAddress.TryParse(host, out var address)
                ? address.ToString() : throw new DbException(Messages.DbNativeBadHost);
        }

        return Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4
            ? host : throw new DbException(Messages.DbNativeBadHost);
    }

    internal static void RequireTools(TaskDatabaseServer server)
    {
        if (!Path.IsPathFullyQualified(server.BinDir) || DbTools.DumpTool(server.BinDir, server.Engine) is null
            || DbTools.QueryTool(server.BinDir, server.Engine) is null)
        {
            string tools = DbTools.NeededTools(server.Engine);
            throw new DbException(Messages.Format(Messages.DbToolMissing, tools, server.BinDir, tools));
        }
    }

    internal static string Run(TaskDatabaseServer server, string tool, IEnumerable<string> arguments, CancellationToken token,
        string? input = null, IReadOnlyDictionary<string, string>? env = null, bool query = false)
    {
        token.ThrowIfCancellationRequested();
        string program = Path.Combine(server.BinDir, DbTools.ExeName(tool));
        if (!Path.IsPathFullyQualified(server.BinDir) || !File.Exists(program))
        {
            throw new DbException(Messages.Format(Messages.DbToolMissing, tool, server.BinDir, DbTools.NeededTools(server.Engine)));
        }

        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        foreach (string key in start.Environment.Keys.Where(k => k.StartsWith("SQLCMD", StringComparison.OrdinalIgnoreCase)
            || k is "SQLPATH" or "ISC_USER" or "ISC_PASSWORD").ToArray())
        {
            start.Environment.Remove(key);
        }
        if (env is not null)
        {
            foreach (var (key, value) in env)
            {
                start.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = start };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (query)
        {
            timeout.CancelAfter(ProcessDbClient.QueryTimeout);
        }

        try
        {
            if (!process.Start())
            {
                throw new DbException(Messages.Format(Messages.DbProgramNotStarted, tool, Messages.DbNoDetails));
            }

            using var registration = timeout.Token.Register(() =>
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
            });
            var output = ReadReply(process.StandardOutput, timeout.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            try
            {
                using (var stdin = process.StandardInput)
                {
                    if (input is not null)
                    {
                        stdin.Write(input);
                    }
                }
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
                Task.WhenAll(output, errors).GetAwaiter().GetResult();
            }
            finally
            {
                if (!process.HasExited)
                {
                    timeout.Cancel();
                    process.WaitForExit(5000);
                }
            }

            timeout.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                throw new DbException(Messages.Format(Messages.DbProgramFailed, tool, process.ExitCode, Messages.DbNoDetails));
            }

            return output.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or Win32Exception or InvalidOperationException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            throw new DbException(timeout.IsCancellationRequested
                ? Messages.Format(Messages.DbTimedOut, tool, ProcessDbClient.QueryTimeout.TotalSeconds)
                : Messages.Format(Messages.DbProgramNotStarted, tool, Messages.DbNoDetails));
        }
    }

    private static async Task<string> ReadReply(StreamReader reader, CancellationToken cancellationToken)
    {
        const int maxChars = 4 * 1024 * 1024;
        var reply = new StringBuilder();
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (reply.Length <= maxChars)
            {
                reply.Append(buffer, 0, count);
            }
        }

        return reply.Length <= maxChars ? reply.ToString() : throw new DbException(Messages.DbOutputInvalid);
    }

    // Server-side tools need an explicitly shared staging directory. Client-side tools get
    // a private, per-export directory (which may briefly contain a mongodump config file).
    internal static IDbDump Stage(string? directory, string extension, Action<string> write, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool own = directory is null;
        if (!own && (!Path.IsPathFullyQualified(directory!) || !Directory.Exists(directory)))
        {
            throw new DbException(Messages.DbStageDirectory);
        }

        try
        {
            directory ??= PrivateFolder();
            string path = Path.Combine(directory, $"custos-{Guid.NewGuid():N}{extension}");
            bool opened = false;
            try
            {
                write(path);
                token.ThrowIfCancellationRequested();
                var file = new FileInfo(path);
                if (!file.Exists || file.Length == 0 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new DbException(Messages.DbOutputInvalid);
                }

                var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
                opened = true;
                return new StagedDump(stream, file.Length, own);
            }
            finally
            {
                if (!opened)
                {
                    Clean(path, own);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            throw new DbException(Messages.Format(Messages.DbStageFailed, directory ?? Path.GetTempPath()));
        }
    }

    private static string PrivateFolder()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Directory.CreateTempSubdirectory("custos-db-").FullName;
        }

        using var identity = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var dir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"custos-db-{Guid.NewGuid():N}"));
        dir.Create(acl);
        return dir.FullName;
    }

    private static void Clean(string path, bool own)
    {
        try
        {
            if (own)
            {
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(Messages.Format(Messages.DbStageCleanup, Path.GetDirectoryName(path)), ex);
        }
    }

    private sealed class StagedDump(FileStream stream, long length, bool own) : IDbDump
    {
        private bool _disposed;
        public Stream Output => stream;
        public DbDumpExit WaitForExit() => stream.Position == length && stream.Length == length
            ? new(0, string.Empty) : new(1, Messages.DbOutputInvalid);

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                stream.Dispose();
                Clean(stream.Name, own);
            }
        }
    }
}
#endif
