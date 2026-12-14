using System.Globalization;
using System.Text;

namespace Custos.Linux.Analysis;

/// <summary>Ephemeral comparison keys. Never serialize the kernel IDs or follow the namespace links.
/// "host" means the agent's own view, which can itself be inside a container.</summary>
internal readonly record struct ProcessNamespaces(ulong? Network, ulong? Mount)
{
    internal static ProcessNamespaces Read(string directory) => new(ReadId(directory, "net"), ReadId(directory, "mnt"));

    internal static string Scope(ulong? current, ulong? agent) =>
        current is null || agent is null ? "unknown" : current == agent ? "host" : "isolated";

    private static ulong? ReadId(string directory, string kind)
    {
        try
        {
            string? link = new FileInfo(Path.Combine(directory, "ns", kind)).LinkTarget;
            string prefix = kind + ":[";
            if (link is not null && link.StartsWith(prefix, StringComparison.Ordinal) && link.EndsWith(']')
                && ulong.TryParse(link.AsSpan(prefix.Length, link.Length - prefix.Length - 1),
                    NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id != 0)
            {
                return id;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Access to another user's namespace may be restricted.
        }

        return null;
    }

    /// <summary>A cgroup path can hint at the runtime, never at the network or mount scope.
    /// Its raw value, container IDs, unit names and pod names stay local to this method.</summary>
    internal static string? RuntimeHint(string directory)
    {
        const int maxBytes = 16 * 1024;
        try
        {
            using var stream = File.OpenRead(Path.Combine(directory, "cgroup"));
            var buffer = new byte[maxBytes + 1];
            int length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length > maxBytes)
            {
                return null;
            }

            string? runtime = null;
            foreach (string row in Encoding.UTF8.GetString(buffer, 0, length).Split('\n'))
            {
                string[] fields = row.Split(':', 3);
                if (fields.Length != 3 || !fields[2].StartsWith('/'))
                {
                    continue;
                }

                foreach (string part in fields[2].Split('/'))
                {
                    if (part is "kubepods" or "kubepods.slice" || part.StartsWith("kubepods-", StringComparison.Ordinal)
                        && part.EndsWith(".slice", StringComparison.Ordinal))
                    {
                        return "kubernetes";
                    }

                    if (part is "docker" || ScopeUnit(part, "docker-"))
                    {
                        runtime ??= "docker";
                    }
                    else if (part is "libpod" or "podman" || ScopeUnit(part, "libpod-"))
                    {
                        runtime ??= "podman";
                    }
                    else if (part is "lxc" || part.StartsWith("lxc.payload.", StringComparison.Ordinal))
                    {
                        runtime ??= "lxc";
                    }
                }
            }

            return runtime;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool ScopeUnit(string component, string prefix) =>
        component.Length > prefix.Length + ".scope".Length && component.StartsWith(prefix, StringComparison.Ordinal)
        && component.EndsWith(".scope", StringComparison.Ordinal);
}
