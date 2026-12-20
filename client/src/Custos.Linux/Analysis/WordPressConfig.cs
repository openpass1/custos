using System.Text;

namespace Custos.Linux.Analysis;

/// <summary>Read a small literal subset of wp-config.php. Never execute PHP, load additional files,
/// expand environment variables or return a fragment of the configuration as a diagnostic.</summary>
internal static class WordPressConfig
{
    internal static AppDefinition Parse(string root, string text)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        List<AppPath> paths = [new("site", root), new("config", Path.Combine(root, "wp-config.php"))];
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!Read(root, text, values))
        {
            return new("wordpress", root, [.. paths], null, ["wp_config_unsupported"]);
        }

        List<string> issues = [];
        // A bare socket path supported by some applications is not a WordPress host.
        // Do not infer localhost and a socket from an empty or missing host prefix.
        var database = values.GetValueOrDefault("DB_NAME") is { } name && values.GetValueOrDefault("DB_HOST") is { } host
            && !host.StartsWith('/') && !host.StartsWith(":/", StringComparison.Ordinal)
            ? AppEndpoints.Parse("mysql", host, name) : null;
        if (database is null)
        {
            issues.Add("wp_database_unknown");
        }

        string? home = Absolute(values.GetValueOrDefault("ABSPATH", root));
        if (home is null)
        {
            issues.Add("wp_config_unsupported");
        }
        else
        {
            paths[0] = new("site", home);
        }

        string? content = values.TryGetValue("WP_CONTENT_DIR", out string? configured)
            ? Absolute(configured) : home is null ? null : Absolute(home + "/wp-content");
        if (content is not null)
        {
            paths.Add(new("content", content));
        }
        else
        {
            issues.Add("wp_content_unknown");
        }

        string? uploads = null;
        if (values.TryGetValue("MULTISITE", out string? multisite) && multisite != "false")
        {
            // Network sites may use per-site uploads or legacy file rewriting.
            issues.Add("wp_multisite");
        }
        else if (values.TryGetValue("UPLOADS", out string? relative))
        {
            // _wp_upload_dir uses ABSPATH . UPLOADS. A leading slash does not mean an external folder.
            if (home is not null && !string.IsNullOrWhiteSpace(relative) && !relative.StartsWith('/'))
            {
                uploads = Absolute(home + "/" + relative);
            }
        }
        else if (content is not null)
        {
            uploads = Absolute(content + "/uploads");
            if (uploads is not null)
            {
                // The upload_path option and plugin filters have not been checked.
                issues.Add("wp_uploads_default");
            }
        }

        if (uploads is not null)
        {
            paths.Add(new("uploads", uploads));
        }
        else
        {
            issues.Add("wp_uploads_unknown");
        }

        return new("wordpress", root, [.. paths], database, [.. issues]);
    }

    private static string? Absolute(string? value)
    {
        if (value is null || !AppEndpoints.ValidPath(value) || Encoding.UTF8.GetByteCount(value) >= 4096
            || value.StartsWith("//", StringComparison.Ordinal)
            || !value.All(c => char.IsLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or ' ' or '+' or '@' or '(' or ')'))
        {
            return null;
        }

        // Do not collapse ".." across a symlink. ValidPath rejects traversal before normalization.
        string normalized = Path.GetFullPath(value);
        return normalized == "/" ? null : Path.TrimEndingDirectorySeparator(normalized);
    }

    private readonly record struct Token(string? Code, string? Literal = null);

    private static bool Read(string root, string text, Dictionary<string, string?> values)
    {
        if (text.Length > 256 * 1024 || text.Contains('\0'))
        {
            return false;
        }

        var source = text.AsSpan().TrimStart('\uFEFF').TrimStart();
        if (!source.StartsWith("<?php", StringComparison.OrdinalIgnoreCase) || source.Length <= 5 || !char.IsWhiteSpace(source[5]))
        {
            return false;
        }

        source = source[5..];
        bool guarded = false;
        bool bootstrapped = false;
        int depth = 0;
        var statement = new List<Token>();
        while (!source.IsEmpty)
        {
            source = source.TrimStart();
            if (source.IsEmpty)
            {
                break;
            }

            if (source.StartsWith("?>", StringComparison.Ordinal))
            {
                // A closing PHP tag also terminates the last statement.
                return source[2..].Trim().IsEmpty && depth == 0 && (!bootstrapped || statement.Count == 0)
                    && Collect(statement.ToArray(), root, values, depth, guarded, complete: true);
            }

            if (source[0] == '#' || source.StartsWith("//", StringComparison.Ordinal))
            {
                int end = source.IndexOfAny('\n', '\r');
                var comment = end < 0 ? source : source[..end];
                if (comment.Contains("?>", StringComparison.Ordinal))
                {
                    return false; // A PHP closing tag takes effect even in a line comment.
                }

                source = source[comment.Length..];
                continue;
            }

            if (source.StartsWith("/*", StringComparison.Ordinal))
            {
                int end = source[2..].IndexOf("*/", StringComparison.Ordinal);
                if (end < 0)
                {
                    return false;
                }

                source = source[(end + 4)..];
                continue;
            }

            if (source[0] is ';' or '{' or '}')
            {
                char delimiter = source[0];
                var tokens = statement.ToArray();
                if (bootstrapped || !Collect(tokens, root, values, depth, guarded, delimiter == ';'))
                {
                    return false;
                }

                bootstrapped = tokens.Length > 0 && tokens[0].Code?.ToLowerInvariant() is "require" or "require_once";
                if (delimiter == '{')
                {
                    guarded = depth == 0 && IsBaseGuard(tokens);
                    depth++;
                }
                else if (delimiter == '}')
                {
                    guarded = false;
                    if (--depth < 0)
                    {
                        return false;
                    }
                }

                statement.Clear();
                source = source[1..];
                continue;
            }

            if (statement.Count >= 1024 || source[0] == '`' || source.StartsWith("<<<", StringComparison.Ordinal))
            {
                return false;
            }

            if (source[0] is '\'' or '"')
            {
                if (!Quoted(ref source, out string? literal))
                {
                    return false;
                }

                statement.Add(new(null, literal));
                continue;
            }

            int count = 1;
            if (IsWord(source[0]))
            {
                while (count < source.Length && IsWord(source[count]))
                {
                    count++;
                }
            }

            statement.Add(new(source[..count].ToString()));
            source = source[count..];
        }

        return depth == 0 && statement.Count == 0;
    }

    private static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or >= '\u0080';

    private static bool Quoted(ref ReadOnlySpan<char> source, out string? literal)
    {
        char quote = source[0];
        literal = null;
        bool dynamic = false;
        var value = new StringBuilder();
        for (int i = 1; i < source.Length; i++)
        {
            char c = source[i];
            if (c == quote)
            {
                source = source[(i + 1)..];
                literal = dynamic ? null : value.ToString();
                return true;
            }

            if (c == '\\' && i + 1 < source.Length)
            {
                c = source[++i];
                if (c != quote && c != '\\')
                {
                    if (quote == '\'')
                    {
                        value.Append('\\');
                    }
                    else if (c != '$')
                    {
                        dynamic = true; // PHP escape syntax outside the supported subset.
                    }
                }
            }
            else if (quote == '"' && c == '$')
            {
                if (source[i - 1] == '{' || (i + 1 < source.Length && source[i + 1] == '{'))
                {
                    return false; // Complex interpolation may contain nested, unescaped quotes.
                }

                dynamic = true;
            }

            value.Append(c);
        }

        return false;
    }

    private static bool IsBaseGuard(ReadOnlySpan<Token> s) =>
        s is [{ Code: "if" }, { Code: "(" }, { Code: "!" }, { Code: "defined" }, { Code: "(" },
            { Literal: "ABSPATH" }, { Code: ")" }, { Code: ")" }];

    private static bool Collect(ReadOnlySpan<Token> s, string root, Dictionary<string, string?> values,
        int depth, bool guarded, bool complete)
    {
        // Alternative control-flow syntax has no braces. Never treat its contents as unconditional.
        if (s.Length > 0 && s[0].Code?.ToLowerInvariant() is "endif" or "endwhile" or "endfor" or "endforeach"
            or "endswitch" or "const" or "namespace" or "goto" or "exit" or "die" or "return")
        {
            return false;
        }

        for (int i = 0; i < s.Length; i++)
        {
            string? word = s[i].Code?.ToLowerInvariant();
            if (word is "include" or "include_once" or "require" or "require_once" or "eval" or "__halt_compiler")
            {
                // The standard bootstrap comes after the configuration. Never inspect another PHP file.
                return i == 0 && word is "require" or "require_once"
                    && (s[1..] is [{ Code: "ABSPATH" }, { Code: "." }, { Literal: "wp-settings.php" }]
                        or [{ Code: "(" }, { Code: "ABSPATH" }, { Code: "." }, { Literal: "wp-settings.php" }, { Code: ")" }]);
            }

            if (word != "define" || s[(i + 1)..] is not [{ Code: "(" }, ..])
            {
                continue;
            }

            if (s[(i + 2)..] is not [{ Literal: { } key }, { Code: "," }, ..])
            {
                return false; // A computed constant name may shadow any setting.
            }

            if (key is not ("DB_NAME" or "DB_HOST" or "ABSPATH" or "WP_CONTENT_DIR" or "UPLOADS" or "MULTISITE"))
            {
                continue;
            }

            bool direct = depth == 0 && i == 0 || key == "ABSPATH" &&
                (guarded && depth == 1 && i == 0 || depth == 0 && IsBaseGuard(s[..i]));
            var expression = s[(i + 4)..];
            if (!complete || !direct || values.ContainsKey(key) || expression is not [.., { Code: ")" }])
            {
                values[key] = null;
                continue;
            }

            expression = expression[..^1];
            if (expression is [.., { Code: "," }])
            {
                expression = expression[..^1];
            }

            values[key] = key == "MULTISITE"
                ? expression is [{ Code: "false" or "FALSE" or "0" }] ? "false" : null
                : Value(expression, root, values, key is "ABSPATH" or "WP_CONTENT_DIR" or "UPLOADS");
        }

        return true;
    }

    private static string? Value(ReadOnlySpan<Token> s, string root, Dictionary<string, string?> values, bool path)
    {
        var result = new StringBuilder();
        while (!s.IsEmpty)
        {
            string? part = s[0].Literal;
            if (path && part is null)
            {
                if (s is [{ Code: "dirname" }, { Code: "(" }, { Code: "__FILE__" }, { Code: ")" }, ..])
                {
                    part = root;
                    s = s[3..];
                }
                else
                {
                    part = s[0].Code switch
                    {
                        "__DIR__" => root,
                        "ABSPATH" => values.GetValueOrDefault("ABSPATH", root + "/"),
                        "WP_CONTENT_DIR" => values.GetValueOrDefault("WP_CONTENT_DIR"),
                        "DIRECTORY_SEPARATOR" => "/",
                        _ => null,
                    };
                }
            }

            if (part is null || result.Length + part.Length > 4096)
            {
                return null;
            }

            result.Append(part);
            if (s.Length == 1)
            {
                return result.ToString();
            }

            if (s[1].Code != ".")
            {
                return null;
            }

            s = s[2..];
        }

        return null;
    }
}
