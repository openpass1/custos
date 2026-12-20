using System.Globalization;
using System.Text;

namespace Custos.Core.Remote;

/// <summary>Source-only authority. The same canonical bytes are checked at both ends.
/// No target, SQL statement, tool path, password or additional arguments can be supplied.</summary>
public sealed record SnapshotScope(string[] Roots, string[] Excludes, string Engine, int Port, string[] Databases)
{
    private const string Tag = "CUSTOS-SCOPE-2";
    private const int MaxBytes = 8192;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public void Validate(string root)
    {
        // A single unfiltered root with no SQL must keep the original wire format.
        if (Roots is { Length: 1 } && Excludes is { Length: 0 } && Databases is { Length: 0 })
        {
            throw new InvalidDataException("Invalid snapshot selection.");
        }
        ValidateContents(root);
    }

    internal void ValidateContents(string root)
    {
        if (Roots is not { Length: >= 1 and <= 16 } || Roots[0] != root || Excludes is not { Length: <= 64 }
            || Databases is not { Length: <= 64 } || Engine is null
            || Roots.Any(path => !ValidPath(path, false) || IsSqliteWork(path))
            || Roots.Distinct(StringComparer.Ordinal).Count() != Roots.Length
            || Roots.Any(path => Roots.Any(parent => path.StartsWith(parent + "/", StringComparison.Ordinal)))
            || Excludes.Any(mask => !ValidPath(mask, true)
                || !Roots.Any(path => mask.StartsWith(path + "/", StringComparison.Ordinal)))
            || Excludes.Distinct(StringComparer.Ordinal).Count() != Excludes.Length
            || !(Engine switch
            {
                "" => Port == 0 && Databases.Length == 0,
                "sqlite" => Port == 0 && Databases.Length > 0,
                "postgresql" => Port is >= 1 and <= 65535 && Databases.Length > 0,
                "mariadb" or "mysql" => Port == 3306 && Databases.Length > 0,
                _ => false,
            })
            || Databases.Any(name => !ValidDatabase(Engine, name))
            || Databases.Distinct(StringComparer.Ordinal).Count() != Databases.Length
            || Utf8.GetByteCount(Canonical()) > MaxBytes
            || Sqlite(Engine) && !ValidSqliteSelection())
        {
            throw new InvalidDataException("Invalid snapshot selection.");
        }
    }

    public static bool ValidPath(string? path, bool mask) => path is { Length: > 1 and <= 1024 }
        && path.StartsWith('/') && !path.EnumerateRunes().Any(r => r == Rune.ReplacementChar
            || Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format)
        && Utf8.GetByteCount(path) <= 1024 && path.IndexOfAny(['\\', '[', ']']) < 0
        && (mask ? !path.Contains("**", StringComparison.Ordinal) : path.IndexOfAny(['*', '?']) < 0)
        && path[1..].Split('/').All(p => p is not ("" or "." or "..") && p == p.Trim() && Utf8.GetByteCount(p) <= 255);

    internal const long MaxSqliteBytes = 1L << 30;
    internal const string SqliteWork = "/var/tmp/custos-helper-sqlite-v1";
    internal static bool IsSqliteWork(string path) => path.Equals(SqliteWork, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(SqliteWork + "/", StringComparison.OrdinalIgnoreCase);

    internal static bool Sqlite(string? engine) => engine == "sqlite";

    // The operator cannot turn an exclusion into another source. SQLite is always a
    // regular file under an explicitly approved root, identified by its full Unix path.
    private bool ValidSqliteSelection()
    {
        byte[][] masks = [.. Excludes.Select(Utf8.GetBytes)];
        string[] reserved = SqliteExclusions(Databases);
        foreach (string file in Databases)
        {
            if (!Roots.Any(root => file.StartsWith(root + "/", StringComparison.Ordinal))
                || reserved.Any(parent => file.StartsWith(parent + "/", StringComparison.Ordinal)))
            {
                return false;
            }
            byte[] path = Utf8.GetBytes(file);
            if (masks.Any(mask => Matches(path, mask)))
            {
                return false;
            }
        }
        return true;
    }

    public static bool ValidDatabase(string engine, string? name) => Sqlite(engine)
        ? name is not null && ValidPath(name, false) && !IsSqliteSidecar(name) && !IsSqliteWork(name)
        : name is { Length: > 0 and <= 64 } && name == name.Trim() && name[0] != '-' && name is not ("." or "..")
        && name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' || engine == "postgresql" && c == '.')
        && (engine switch
        {
            "postgresql" => Utf8.GetByteCount(name) <= 63 && name.ToLowerInvariant() is not ("postgres" or "template0" or "template1"),
            "mysql" or "mariadb" => name.ToLowerInvariant() is not ("information_schema" or "mysql" or "performance_schema" or "sys"),
            _ => false,
        });

    private static bool IsSqliteSidecar(string name) =>
        name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

    internal string[] RelativeSqliteFiles(string mount) => Sqlite(Engine) ? Relative(mount, Databases) : [];

    internal static string[] SqliteExclusions(IEnumerable<string> files) =>
        [.. files.SelectMany(file => new[] { file, file + "-wal", file + "-shm", file + "-journal" })];

    public bool SameAs(SnapshotScope? other) => other is not null && Engine == other.Engine && Port == other.Port
        && Roots is not null && Excludes is not null && Databases is not null
        && other.Roots is not null && other.Excludes is not null && other.Databases is not null
        && Roots.SequenceEqual(other.Roots, StringComparer.Ordinal) && Excludes.SequenceEqual(other.Excludes, StringComparer.Ordinal)
        && Databases.SequenceEqual(other.Databases, StringComparer.Ordinal);

    private string Canonical() => string.Join('\n', new string[] { Tag, Roots.Length.ToString(CultureInfo.InvariantCulture) }
        .Concat(Roots).Append(Excludes.Length.ToString(CultureInfo.InvariantCulture)).Concat(Excludes)
        .Append(Engine).Append(Port.ToString(CultureInfo.InvariantCulture)).Concat(Databases));

    public string Encode()
    {
        Validate(Roots?.FirstOrDefault() ?? "");
        return Convert.ToBase64String(Utf8.GetBytes(Canonical()));
    }

    public static SnapshotScope Decode(string encoded)
    {
        if (encoded is not { Length: > 0 and <= 10924 })
        {
            throw new InvalidDataException();
        }
        try
        {
            var fields = Utf8.GetString(Convert.FromBase64String(encoded)).Split('\n');
            int i = 0;
            string Next() => i < fields.Length ? fields[i++] : throw new InvalidDataException();
            int Number(int max) => int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                && n >= 0 && n <= max ? n : throw new InvalidDataException();
            string[] List(int max)
            {
                int count = Number(max);
                if (fields.Length - i < count)
                {
                    throw new InvalidDataException();
                }
                int start = i;
                i += count;
                return fields[start..i];
            }
            if (Next() != Tag)
            {
                throw new InvalidDataException();
            }
            var scope = new SnapshotScope(List(16), List(64), Next(), Number(65535), fields[i..]);
            return scope.Encode() == encoded ? scope : throw new InvalidDataException();
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            throw new InvalidDataException("Invalid snapshot selection.");
        }
    }

    private static string[] Relative(string mount, string[] paths)
    {
        string prefix = mount == "/" ? mount : mount + "/";
        return [.. paths.Select(path => path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.Ordinal)
            ? path[prefix.Length..] : throw new InvalidDataException("Path outside approved mount."))];
    }

    public string[] RelativeRoots(string mount) => Relative(mount, Roots);
    public string[] RelativeExcludes(string mount) => Relative(mount, Excludes);

    /// <summary>GNU tar anchored matching in the C locale. A wildcard never crosses a slash.
    /// A matching folder excludes its entire subtree.</summary>
    internal static bool Matches(ReadOnlySpan<byte> path, ReadOnlySpan<byte> pattern)
    {
        int p = 0, m = 0, star = -1, mark = -1;
        while (p < path.Length)
        {
            if (m == pattern.Length && path[p] == '/')
            {
                return true;
            }
            if (m < pattern.Length && pattern[m] == '*')
            {
                star = ++m;
                mark = p;
            }
            else if (m < pattern.Length && (pattern[m] == path[p] || pattern[m] == '?' && path[p] != '/'))
            {
                if (path[p] == '/')
                {
                    star = -1;
                }
                p++;
                m++;
            }
            else if (star >= 0 && mark < path.Length && path[mark] != '/')
            {
                p = ++mark;
                m = star;
            }
            else
            {
                return false;
            }
        }
        return m == pattern.Length || m == pattern.Length - 1 && pattern[m] == '*';
    }
}
