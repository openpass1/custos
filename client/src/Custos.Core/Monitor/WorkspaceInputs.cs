using System.Globalization;
using System.Text;
using Custos.Core.Backup;

namespace Custos.Core.Monitor;

/// <summary>Lexical checks for Linux workspace permissions. Only the service can verify
/// the local directories, mount identities and selected tasks.</summary>
public static class WorkspaceInputs
{
    private const string Dovecot = "/etc/dovecot";
    private static readonly string[] Protected = ["/boot", "/dev", "/etc", "/proc", "/root", "/run", "/sys",
        "/opt/custos", "/var/lib/custos", "/var/log/custos", CustosInfo.DataDirectory, CustosInfo.LogsDirectory];

    private static bool Below(string path, string root) => path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    public static bool Overlap(string a, string b) => Below(a, b) || Below(b, a);

    public static bool ValidPath(string? path) => ValidPath(path, application: false);

    // The wizard also requires literal paths. Only Dovecot itself can be granted under /etc.
    public static bool ValidApplicationRoot(string? path) =>
        (path == Dovecot || ValidPath(path)) && !PathVariables.HasVariables(path);

    /// <summary>Allows descendants of the Dovecot root for application reads only.
    /// Never use this for granting a root, listing storage or writing.</summary>
    public static bool ValidApplicationPath(string? path) => ValidPath(path, application: true);

    private static bool ValidPath(string? path, bool application) => path is { Length: > 1 and <= 1024 } && path[0] == '/' && !path.EndsWith('/')
        && !path.Contains("//", StringComparison.Ordinal) && !path.Contains('\\') && Printable(path)
        && Encoding.UTF8.GetByteCount(path) <= 1024 && path.Count(c => c == '/') <= 64
        && !path.Split('/').Any(s => s is "." or ".." || s.Trim() != s || Encoding.UTF8.GetByteCount(s) > 255)
        && !Protected.Any(p => Below(path, p) && !(application && p == "/etc" && Below(path, Dovecot)));

    private static bool Printable(string value) => !value.EnumerateRunes().Any(r =>
        r == Rune.ReplacementChar || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format);

    public static bool ValidConnectionLine(string line) => !line.Contains('\\') && Printable(line);

    // A UUID always means an id. A missing, noncanonical or mistyped UUID must
    // never fall through to a task deliberately named after that id.
    public static string? ApplicationSelector(string? value)
    {
        if (value is not { Length: > 0 and <= 160 } || value.Trim() != value || value.StartsWith('-')
            || !Printable(value) || Encoding.UTF8.GetByteCount(value) > 160)
        {
            return null;
        }
        if (Guid.TryParse(value, out var id))
        {
            string canonical = id.ToString("D");
            return id != Guid.Empty && value.Equals(canonical, StringComparison.OrdinalIgnoreCase) ? canonical : null;
        }
        return value is { Length: >= 24 } && value[8] == '-' && value[13] == '-' && value[18] == '-' && value[23] == '-'
            ? null : value;
    }
}
