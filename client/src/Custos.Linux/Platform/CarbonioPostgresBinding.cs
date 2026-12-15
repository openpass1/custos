using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Custos.Service.Platform;

internal sealed class CarbonioPostgresBindingException()
    : IOException("Could not match the Carbonio database services to this local PostgreSQL cluster.");

// CE registers a Consul service for each PostgreSQL database. The normal single-server setup
// uses the *same* name for the package, rendered service, database and owner. Refuse shared,
// remote or ambiguous layouts instead of guessing from the existence of a single postmaster.
internal static partial class CarbonioPostgresBinding
{
    internal const string ServiceDirectory = "/etc/zextras/service-discover";

    internal sealed record Binding(string SystemId, string[] Databases);

    internal static Binding Verify(string directory, IEnumerable<string> installed, int port, string configuration, bool localMailstore)
    {
        try
        {
            var packages = installed.ToHashSet(StringComparer.Ordinal);
            var expected = packages.Where(IsDatabase).ToHashSet(StringComparer.Ordinal);
            if (expected.Count == 0 || !Directory.Exists(directory))
            {
                throw new CarbonioPostgresBindingException();
            }

            // A service installed without its DB package may be pointing at another node.
            foreach (string service in new[] { "files", "tasks", "preview", "ws-collaboration", "message-dispatcher", "notification-push" })
            {
                if ((packages.Contains($"carbonio-{service}-ce") || packages.Contains($"carbonio-{service}"))
                    && !expected.Contains($"carbonio-{service}-db"))
                {
                    throw new CarbonioPostgresBindingException();
                }
            }

            var bindings = new HashSet<string>(StringComparer.Ordinal);
            foreach (string file in Directory.EnumerateFileSystemEntries(directory, "carbonio-*-db.*"))
            {
                if (Path.GetExtension(file) is not (".hcl" or ".json"))
                {
                    continue;
                }

                string service = Path.GetFileNameWithoutExtension(file);
                if (!expected.Contains(service) || !bindings.Add(service) || Path.GetExtension(file) != ".hcl"
                    || !IsLocalService(CarbonioInventory.ReadFile(file, 64 * 1024), service, port))
                {
                    throw new CarbonioPostgresBindingException();
                }
            }

            using var json = JsonDocument.Parse(configuration);
            var root = json.RootElement;
            string? identity = root.GetProperty("system").GetString();
            if (!bindings.SetEquals(expected) || !ulong.TryParse(identity, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
                || id == 0 || root.GetProperty("port").GetInt32() != port || !root.GetProperty("valid").GetBoolean())
            {
                throw new CarbonioPostgresBindingException();
            }

            var actual = new HashSet<string>(StringComparer.Ordinal);
            foreach (var database in root.GetProperty("databases").EnumerateArray())
            {
                if (database.GetString() is not { } name || !actual.Add(name))
                {
                    throw new CarbonioPostgresBindingException();
                }
            }

            string[] databases = [.. actual.Order(StringComparer.Ordinal)];
            actual.Remove("carbonio_adm");
            // CE ships the mailbox sidecar in some packages even though the CE bootstrap
            // creates no matching database. Its registration must *still* point to this PG.
            // Never use this exception alone to identify an otherwise unrelated cluster.
            if (localMailstore && packages.Contains("carbonio-appserver-db") && packages.Contains("carbonio-files-ce")
                && expected.Contains("carbonio-files-db") && expected.Contains("carbonio-mailbox-db")
                && !actual.Contains("carbonio-mailbox-db"))
            {
                expected.Remove("carbonio-mailbox-db");
                // Only recognise a complete known Mailbox schema. A standalone database called
                // "backup" or "auth" could just as well belong to a different application.
                string[] mailbox = ["abq", "activesync", "auth", "backup", "core", "ha", "powerstore"];
                if (mailbox.All(actual.Contains))
                {
                    expected.UnionWith(mailbox);
                }
            }

            return actual.SetEquals(expected) ? new Binding(identity!, databases) : throw new CarbonioPostgresBindingException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or ArgumentException)
        {
            // Service registrations and database catalogues must not be echoed to the agent log.
            throw new CarbonioPostgresBindingException();
        }
    }

    private static bool IsDatabase(string package) =>
        package != "carbonio-appserver-db" && package.StartsWith("carbonio-", StringComparison.Ordinal) && package.EndsWith("-db", StringComparison.Ordinal);

    // Accept only the rendered vendor template (e.g. zextras/carbonio-files-db,
    // package/carbonio-files-db-template.hcl). No evaluation of HCL, templates, env files or shell.
    // Requiring the complete shape prevents a second registration or a commented-out value
    // from supplying false evidence of a local binding.
    internal static bool IsLocalService(string content, string service, int port)
    {
        string[] lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !s.StartsWith('#') && !s.StartsWith("//", StringComparison.Ordinal)).ToArray();
        if (lines is not ["services {", "check {", var tcp, var timeout, var interval, "}", "connect {",
            .. var sidecar, "}", var name, var number, "}"])
        {
            return false;
        }

        // Older packages use Consul's default loopback upstream. A declared proxy address
        // must agree with the health check; an unexpected proxy override is not evidence.
        bool loopback = sidecar switch
        {
            ["sidecar_service {", "}"] or ["sidecar_service {}"] or ["sidecar_service = {}"] => true,
            ["sidecar_service {", "proxy {", var address, "}", "}"] => Value(address, "local_service_address") == "\"127.0.0.1\"",
            _ => false,
        };
        string socketPort = port.ToString(CultureInfo.InvariantCulture);
        return loopback && Value(tcp, "tcp") == $"\"127.0.0.1:{socketPort}\""
            && Value(number, "port") == socketPort && Value(name, "name") == $"\"{service}\""
            && Duration().IsMatch(Value(timeout, "timeout")) && Duration().IsMatch(Value(interval, "interval"));

        static string Value(string line, string key) =>
            line.Split('=', StringSplitOptions.TrimEntries) is [var item, var value] && item == key ? value : "";
    }

    [GeneratedRegex("^\"([0-9]+(ns|us|ms|s|m|h))+\"$")]
    private static partial Regex Duration();
}
