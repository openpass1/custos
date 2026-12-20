using System.Net;
using Custos.Core.Model;
using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Analysis;

internal sealed partial record AppDefinition
{
    internal ProfilePin? Installed { get; init; }
    internal NextcloudLayout? Nextcloud { get; init; }
    internal LocalStorageWitness? LocalStorage { get; init; }
}

internal sealed record ApplicationReview(string[] WordPress, string? Sites, string? Dovecot, bool Incomplete, ApplicationPlan[] Plans)
{
    public string[]? Discover { get; init; }
    public string[]? SearchRoots { get; init; }
    public string[]? SearchWarnings { get; init; }
    public PlanChange[]? Changes { get; init; }
}

internal sealed record ApplicationPlan(string Kind, string Root, AppPath[] Paths, AppDatabase? Database, string[] Issues,
    AppBinding? Binding, string State = "review")
{
    public string[]? Evidence { get; init; }
    public ProfilePin? Installed { get; init; }
}
internal sealed record AppBinding(string Endpoint, int? Source, string Visibility, string Selection, string Scope, string Grants);
internal sealed record PlanChange(string Kind, string Root, string Change, string? Path = null,
    VolumeFact? Expected = null, VolumeFact? Actual = null);

internal static partial class AppEndpoints
{
    internal static bool ExplicitHost(string host)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            // IPAddress also accepts legacy IPv4 forms such as 127.1 and octal octets.
            return !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any)
                && (host.Contains(':') || host == address.ToString());
        }

        // localhost may silently select a local socket. Keep DNS literal and never resolve it.
        return host != "localhost" && host.Any(char.IsAsciiLetter)
            && host.Split('.').All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-'
                && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    // Only compare endpoints whose transport is unambiguous. In particular, localhost in
    // mysqli may mean a default Unix socket even with an explicit port. Never infer a host
    // port from a container, match via a DNS lookup or use an application password here.
    internal static bool Matches(AppDatabase app, TaskDatabaseServer server)
    {
        if (!(app.Family == "mysql" ? DbEngines.IsMySqlFamily(server.Engine) : server.Engine == DbEngines.PostgreSql)
            || app.Socket is not null || app.Host == "localhost" || app.Port is null
            || !app.Host.Equals(server.Host, StringComparison.OrdinalIgnoreCase)
            || app.Port != (server.Port ?? DbEngines.DefaultPort(server.Engine)))
        {
            return false;
        }
        // Without an account the local agent uses peer/socket access for PostgreSQL and
        // the default MySQL port. That is not the TCP endpoint described by this config.
        return server.CredentialId is not null || !DbFinder.IsThisComputer(server.Host)
            || (app.Family == "mysql" && app.Port != DbEngines.DefaultPort(server.Engine));
    }
}
