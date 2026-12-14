using System.Globalization;
using System.Text;

namespace Custos.Linux.Analysis;

/// <summary>Static, deliberately limited Dovecot 2.3 Maildir profile. Never evaluate variables, queries or plugins.</summary>
internal static class DovecotConfig
{
    internal static AppDefinition Parse(string root, Func<string, string?> read, Func<string, string[]> glob)
    {
        if (!AnalysisRequest.ValidRoot(root))
        {
            return new("dovecot", root, [], null, ["dovecot_config"]);
        }

        return new Profile(root.TrimEnd('/'), read, glob).Build();
    }

    private sealed class Section(string kind, string name)
    {
        internal string Kind { get; } = kind;
        internal string Name { get; } = name;
        internal string? Driver { get; set; }
        internal string? Args { get; set; }
        internal string? Location { get; set; }
        internal string? Prefix { get; set; }
    }

    private sealed class Profile(string root, Func<string, string?> read, Func<string, string[]> glob)
    {
        private readonly HashSet<string> _issues = new(StringComparer.Ordinal);
        private readonly HashSet<string> _active = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sql = new(StringComparer.Ordinal);
        private readonly List<AppPath> _paths = [new("config", root)];
        private readonly List<Section> _namespaces = [];
        private int _files;
        private int _includes;
        private int _chars;
        private string? _location;
        private string? _home;
        private AppDatabase? _database;

        internal AppDefinition Build()
        {
            var stack = new Stack<Section>();
            foreach (string line in Lines(Path.Combine(root, "dovecot.conf")))
            {
                if (line.EndsWith('{'))
                {
                    if (stack.Count >= 12)
                    {
                        _issues.Add("dovecot_limit");
                        break;
                    }

                    string[] parts = line[..^1].Trim().Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
                    stack.Push(new Section(parts.FirstOrDefault() ?? "", parts.ElementAtOrDefault(1) ?? ""));
                }
                else if (line == "}")
                {
                    if (stack.TryPop(out var section))
                    {
                        Finish(section, stack.Count > 0);
                    }
                    else
                    {
                        _issues.Add("dovecot_config");
                    }
                }
                else
                {
                    var (key, value) = Setting(line);
                    if (key.Length == 0 || key.Contains('{'))
                    {
                        _issues.Add("dovecot_config");
                    }
                    else if (key is "mail_location" or "mail_home")
                    {
                        if (stack.Count > 0)
                        {
                            _issues.Add("mail_overrides");
                        }
                        else if (key == "mail_home")
                        {
                            _home = Unique(_home, value, "mail_overrides");
                        }
                        else
                        {
                            _location = Unique(_location, value, "mail_overrides");
                        }
                    }
                    else if (stack.TryPeek(out var current))
                    {
                        switch (key)
                        {
                            case "driver": current.Driver = Unique(current.Driver, value, "dovecot_config"); break;
                            case "args": current.Args = Unique(current.Args, value, "dovecot_config"); break;
                            case "location": current.Location = Unique(current.Location, value, "mail_overrides"); break;
                            case "prefix": current.Prefix = value; break;
                            case "default_fields" or "override_fields" when value.Length > 0: _issues.Add("mail_overrides"); break;
                        }
                    }
                    else if (key is "dovecot_config_version" or "mail_driver" or "mail_path")
                    {
                        _issues.Add("dovecot_config");
                    }
                }
            }

            if (stack.Count > 0)
            {
                _issues.Add("dovecot_config");
            }

            if (!string.IsNullOrEmpty(_location))
            {
                Maildir(_location, "mail");
            }

            foreach (var section in _namespaces)
            {
                bool archive = section.Name.Equals("archive", StringComparison.OrdinalIgnoreCase)
                    || section.Prefix?.StartsWith("archive", StringComparison.OrdinalIgnoreCase) == true;
                Maildir(section.Location!, archive ? "archive" : "mail");
            }

            if (!_paths.Exists(p => p.Role == "mail"))
            {
                _issues.Add("mail_location");
            }
            if (!string.IsNullOrEmpty(_home))
            {
                AddPath("home", _home);
            }
            if (_sql.Count == 0)
            {
                _issues.Add("mail_sql");
            }

            var database = _issues.Contains("mail_sql") || _issues.Contains("mail_sql_ambiguous")
                || _issues.Contains("dovecot_limit") || _issues.Contains("dovecot_config") ? null : _database;
            return new("dovecot", root, [.. _paths], database, [.. _issues.Order(StringComparer.Ordinal)]);
        }

        private string Unique(string? previous, string current, string issue)
        {
            if (previous is not null && previous != current)
            {
                _issues.Add(issue);
            }
            return current;
        }

        private void Finish(Section section, bool nested)
        {
            if (section.Kind == "namespace" && !string.IsNullOrEmpty(section.Location))
            {
                if (nested)
                {
                    _issues.Add("mail_overrides");
                }
                else if (_namespaces.Count < 16)
                {
                    if (section.Name.Length > 0 && _namespaces.Exists(n => n.Name == section.Name && n.Location != section.Location))
                    {
                        _issues.Add("mail_overrides");
                    }
                    _namespaces.Add(section);
                }
                else
                {
                    _issues.Add("dovecot_limit");
                }
            }
            else if (section.Kind is "passdb" or "userdb")
            {
                if (section.Driver == "sql")
                {
                    if (_sql.Count >= 64)
                    {
                        _issues.Add("dovecot_limit");
                    }
                    else if (nested || section.Args is null || Local(root, section.Args) is not { } file)
                    {
                        _issues.Add("mail_sql");
                    }
                    else if (_sql.Add(file))
                    {
                        Sql(file);
                    }
                }
                else if (section.Kind == "passdb" || section.Driver != "static"
                    || section.Args?.Contains("home=", StringComparison.Ordinal) == true
                    || section.Args?.Contains("mail=", StringComparison.Ordinal) == true)
                {
                    _issues.Add("mail_overrides");
                }
            }
        }

        private void Maildir(string location, string role)
        {
            string[] parts = location.Split(':');
            if (parts.Length < 2 || parts[0] != "maildir")
            {
                _issues.Add("mail_location");
                return;
            }

            if (parts.Length > 32)
            {
                _issues.Add("dovecot_limit");
                return;
            }

            AddPath(role, parts[1]);
            foreach (string option in parts.Skip(2))
            {
                var (key, value) = Setting(option);
                switch (key)
                {
                    case "INDEX" or "INDEXPVT" when value != "MEMORY": AddPath("index", value); break;
                    case "CONTROL": AddPath("control", value); break;
                    case "INBOX": AddPath(role, value); break;
                    case "ALT": AddPath("archive", value); break;
                    case "INDEX" or "INDEXPVT" or "LAYOUT" or "DIRNAME": break;
                    default: _issues.Add("mail_location"); break;
                }
            }
        }

        private void AddPath(string role, string path)
        {
            if (role != "home" && _home is not null && AnalysisRequest.ValidRoot(_home))
            {
                foreach (string variable in new[] { "~", "%h", "%{home}" })
                {
                    if (path == variable || path.StartsWith(variable + "/", StringComparison.Ordinal))
                    {
                        path = _home.TrimEnd('/') + path[variable.Length..];
                        break;
                    }
                }
            }

            if (!AnalysisRequest.ValidRoot(path) || path.Any(c => c is '$' or '\\' or '=' or '<' or '>' or '*' or '?' or '"'))
            {
                _issues.Add("mail_location");
                return;
            }

            // Report the static parent as a hint only. The suffix belongs to a particular login.
            int marker = path.IndexOf('%', StringComparison.Ordinal);
            if (marker >= 0)
            {
                _issues.Add("mail_template");
                int parent = path.LastIndexOf('/', marker);
                if (parent < 1 || parent != marker - 1 || !MailboxVariable(path.AsSpan(marker + 1)))
                {
                    _issues.Add("mail_location");
                    return;
                }
                path = path[..parent];
            }

            path = path.TrimEnd('/');
            if (!AnalysisRequest.ValidRoot(path))
            {
                _issues.Add("mail_location");
            }
            else if (_paths.Count >= 12)
            {
                _issues.Add("dovecot_limit");
            }
            else if (!_paths.Exists(p => p.Path == path && (p.Role == role || role == "home")))
            {
                _paths.Add(new(role, path));
            }
        }

        private static bool MailboxVariable(ReadOnlySpan<char> tail)
        {
            // %u, %n and %d may use case modifiers, e.g. %Ln. Reject a guessed parent
            // for a computed lookup, a plugin expansion or a literal percent sign.
            if (tail.StartsWith("{user}", StringComparison.Ordinal) ||
                tail.StartsWith("{username}", StringComparison.Ordinal) || tail.StartsWith("{domain}", StringComparison.Ordinal))
            {
                return true;
            }

            if (tail is ['L' or 'U', ..]) tail = tail[1..];
            return tail is ['u' or 'n' or 'd', ..];
        }

        private void Sql(string file)
        {
            string? driver = null;
            string? connect = null;
            foreach (string line in Lines(file))
            {
                var (key, value) = Setting(line);
                switch (key)
                {
                    case "driver": driver = Unique(driver, value, "mail_sql_ambiguous"); break;
                    case "connect": connect = Unique(connect, value, "mail_sql_ambiguous"); break;
                    case "user_query" when value.Length > 0:
                    case "password_query" when value.Contains("userdb_", StringComparison.OrdinalIgnoreCase):
                        _issues.Add("mail_overrides");
                        break;
                }
            }

            string? family = driver switch { "mysql" or "mariadb" => "mysql", "pgsql" or "postgresql" => "postgresql", _ => null };
            if (family is null || connect is null)
            {
                _issues.Add("mail_sql");
                return;
            }

            string? host = null;
            string? name = null;
            int? port = null;
            foreach (var (key, value) in ConnectionFields(connect))
            {
                switch (key)
                {
                    case "host": host = Unique(host, value, "mail_sql_ambiguous"); break;
                    case "dbname": name = Unique(name, value, "mail_sql_ambiguous"); break;
                    case "port":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number is < 1 or > 65535)
                        {
                            _issues.Add("mail_sql");
                        }
                        else if (port is not null && port != number)
                        {
                            _issues.Add("mail_sql_ambiguous");
                        }
                        else
                        {
                            port = number;
                        }
                        break;
                    default: _issues.Add("mail_sql_ambiguous"); break;
                }
            }

            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(name)
                || AppEndpoints.Parse(family, host, name, port) is not { } db)
            {
                _issues.Add("mail_sql");
            }
            else if (_database is not null && db != _database)
            {
                _issues.Add("mail_sql_ambiguous");
            }
            else
            {
                _database = db;
            }
        }

        // Match complete key/value pairs. Text inside quoted passwords must never be treated as an endpoint.
        private IEnumerable<(string Key, string Value)> ConnectionFields(string text)
        {
            int i = 0;
            while (i < text.Length)
            {
                int start = i;
                while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_')) i++;
                string key = text[start..i];
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                if (key.Length == 0 || i == text.Length || text[i++] != '=')
                {
                    _issues.Add("mail_sql");
                    yield break;
                }

                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                char quote = i < text.Length && text[i] is '"' or '\'' ? text[i++] : '\0';
                start = i;
                while (i < text.Length && (quote == 0 ? !char.IsWhiteSpace(text[i]) : text[i] != quote))
                {
                    if (text[i] == '\\' && i + 1 < text.Length) i++;
                    i++;
                }
                int end = i;
                if (quote != 0 && (i == text.Length || ++i < text.Length && !char.IsWhiteSpace(text[i])))
                {
                    _issues.Add("mail_sql");
                    yield break;
                }

                if (key is "host" or "port" or "dbname" or "service" or "servicefile" or "hostaddr" or "socket" or "unix_socket")
                {
                    yield return (key, text[start..end]);
                }

                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            }
        }

        private string? Local(string parent, string path)
        {
            // Reject parent traversal before lexical normalization. A link followed by ".."
            // could otherwise select a different local file from the one Dovecot reads.
            if (string.IsNullOrEmpty(path) || path.Length > 4096 || path.Any(char.IsControl) || path.Contains('$')
                || path.Contains('%') || path.Contains('[') || path.StartsWith("//", StringComparison.Ordinal)
                || path.Split('/').Contains("..", StringComparer.Ordinal))
            {
                return null;
            }

            string absolute = Path.GetFullPath(path, parent);
            return absolute.Length <= 4096 && absolute.StartsWith(root + "/", StringComparison.Ordinal) ? absolute : null;
        }

        private IEnumerable<string> Lines(string file, bool optional = false)
        {
            if (_active.Count >= 8 || ++_files > 64)
            {
                _issues.Add("dovecot_limit");
                yield break;
            }
            if (!_active.Add(file))
            {
                _issues.Add("dovecot_config");
                yield break;
            }

            try
            {
                string? text = read(file);
                if (text is null)
                {
                    if (!optional) _issues.Add("dovecot_config");
                    yield break;
                }
                if (text.Length > 1_048_576 - _chars)
                {
                    _issues.Add("dovecot_limit");
                    yield break;
                }

                _chars += text.Length;
                using var reader = new StringReader(text);
                var pending = new StringBuilder();
                while (reader.ReadLine() is { } raw)
                {
                    if (pending.Length + raw.Length > 16384)
                    {
                        _issues.Add("dovecot_limit");
                        yield break;
                    }

                    string line = WithoutComment(raw).Trim();
                    if (line.EndsWith('\\'))
                    {
                        pending.Append(line.AsSpan(0, line.Length - 1)).Append(' ');
                        continue;
                    }
                    if (pending.Length > 0)
                    {
                        line = pending.Append(line).ToString().Trim();
                        pending.Clear();
                    }
                    if (line.Length == 0) continue;
                    if (!line.StartsWith('!'))
                    {
                        yield return line;
                        continue;
                    }

                    if (++_includes > 64)
                    {
                        _issues.Add("dovecot_limit");
                        yield break;
                    }
                    var parts = line.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
                    bool canSkip = parts[0] == "!include_try";
                    if (parts.Length != 2 || !(canSkip || parts[0] == "!include")
                        || Local(Path.GetDirectoryName(file)!, Unquote(parts[1])) is not { } pattern)
                    {
                        _issues.Add("dovecot_config");
                        continue;
                    }

                    string[] matches = pattern.AsSpan().ContainsAny('*', '?') ? glob(pattern) : [pattern];
                    if (matches.Length == 0 && !canSkip) _issues.Add("dovecot_config");
                    if (matches.Length > 64 - _files)
                    {
                        _issues.Add("dovecot_limit");
                        yield break;
                    }
                    foreach (string match in matches)
                    {
                        if (!AnalysisRequest.ValidRoot(match) || !match.StartsWith(root + "/", StringComparison.Ordinal))
                        {
                            _issues.Add("dovecot_config");
                            continue;
                        }
                        foreach (string nested in Lines(match, canSkip)) yield return nested;
                    }
                }
                if (pending.Length > 0) _issues.Add("dovecot_config");
            }
            finally
            {
                _active.Remove(file);
            }
        }

        private static string WithoutComment(string line)
        {
            char quote = '\0';
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '\\') i++;
                else if (quote != 0 && c == quote) quote = '\0';
                else if (quote == 0 && c is '\'' or '"') quote = c;
                else if (quote == 0 && c == '#') return line[..i];
            }
            return line;
        }

        private static (string Key, string Value) Setting(string line)
        {
            int equals = line.IndexOf('=', StringComparison.Ordinal);
            return equals < 0 ? ("", "") : (line[..equals].Trim(), Unquote(line[(equals + 1)..]));
        }

        private static string Unquote(string value)
        {
            string text = value.Trim();
            return text.Length >= 2 && text[0] is '"' or '\'' && text[^1] == text[0] ? text[1..^1] : text;
        }
    }
}
