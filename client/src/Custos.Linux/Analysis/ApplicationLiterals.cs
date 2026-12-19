using System.Globalization;
using System.Net;

namespace Custos.Linux.Analysis;

// Only literal allowlisted facts pass out of the config readers. Never serialize the raw input.
internal sealed partial record AppDefinition(string Kind, string Root, AppPath[] Paths, AppDatabase? Database, string[] Issues);
internal sealed record AppPath(string Role, string Path);
internal sealed record AppDatabase(string Family, string Host, int? Port, string Name, string? Socket = null);

internal static partial class AppEndpoints
{
    internal static bool ValidPath(string path) => path is { Length: > 0 and <= 4096 } && path[0] == '/' && !path.Any(char.IsControl)
        && !path.Split('/').Any(piece => piece is "." or "..");

    internal static AppDatabase? Parse(string family, string host, string name, int? port = null, string? socket = null)
    {
        if (family is not ("mysql" or "postgresql") || name.Length is 0 or > 128 ||
            !name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.') || host.Length > 4096)
        {
            return null;
        }

        if (host.StartsWith('/'))
        {
            if (socket is not null)
            {
                return null;
            }
            socket = host;
            host = "localhost";
        }
        // WordPress accepts localhost:/path/to/socket, [IPv6]:port and host:port:/socket.
        int slash = host.IndexOf(":/", StringComparison.Ordinal);
        if (slash >= 0)
        {
            if (socket is not null)
            {
                return null;
            }
            socket = host[(slash + 1)..];
            host = host[..slash];
        }
        if (socket is not null && (!ValidPath(socket) || socket == "/" ||
            !socket.All(c => char.IsLetterOrDigit(c) || c is '/' or '.' or '-' or '_')))
        {
            return null;
        }
        int colon = host.LastIndexOf(':');
        if (colon >= 0 && (host.IndexOf(':') == colon || host[..colon].EndsWith(']')))
        {
            if (port is not null || !int.TryParse(host.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int number))
            {
                return null;
            }
            port = number;
            host = host[..colon];
        }
        if (host.StartsWith('[') && host.EndsWith(']') && host.Contains(':'))
        {
            host = host[1..^1];
        }
        if (host.Length == 0 && socket is not null)
        {
            host = "localhost";
        }
        if (port is <= 0 or > 65535 || host.Length is 0 or > 253 ||
            !host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '_') ||
            (host.Contains(':') && !IPAddress.TryParse(host, out _)) ||
            (socket is not null && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        return new(family, host.ToLowerInvariant(), port, name, socket);
    }
}
