using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Service.Platform;
using Custos.Linux.Profiles;

namespace Custos.Linux.Analysis;

/// <summary>One opt-in review. No catalog, credentials or identity guesses are retained between requests.</summary>
internal sealed class ApplicationInventory(AnalysisRequest request, IReadOnlyList<TaskDatabaseServer>? servers)
{
    internal const int MaxSites = 8;
    private readonly List<ApplicationPlan> _plans = [];
    private bool _incomplete;
    private string[]? _searchWarnings;

    internal NextcloudLayout? Nextcloud { get; private set; }
    internal LocalStorageWitness? LocalStorage { get; private set; }

    internal ApplicationPlan? SinglePlan => !_incomplete && _plans.Count == 1 ? _plans[0] : null;

    internal static ApplicationInventory ReadProfile(ApplicationProfile profile, string root,
        IReadOnlyList<TaskDatabaseServer> servers, CancellationToken token)
    {
        var scan = new ApplicationInventory(new AnalysisRequest([]), servers);
        var files = new AppFiles(root, token);
        var definition = ProfileDiscovery.Read(profile, root, files);
        scan.Nextcloud = definition.Nextcloud;
        scan.LocalStorage = definition.LocalStorage;
        scan.Add(definition, files.Incomplete);
        return scan;
    }

    internal static ApplicationInventory Read(AnalysisRequest request, TaskDefinition? task, CancellationToken token)
    {
        var scan = new ApplicationInventory(request, task?.DbServers);
        if (request.Discover is { } selected)
        {
            var discovery = new ApplicationDiscovery(token);
            foreach (var match in discovery.Find(selected))
            {
                scan.Add(match.Definition, match.Incomplete, match.Evidence);
            }
            scan._searchWarnings = discovery.Warnings;
            scan._incomplete |= scan._searchWarnings.Length > 0;
            return scan;
        }
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (string input in request.WordPress)
        {
            string root = Path.TrimEndingDirectorySeparator(input);
            if (roots.Add(root))
            {
                var files = new AppFiles(root, token);
                scan.Site(root, files.Read(Path.Combine(root, "wp-config.php")), files.Incomplete);
            }
        }

        if (request.Sites is { } folder)
        {
            string parent = Path.TrimEndingDirectorySeparator(folder);
            var files = new AppFiles(parent, token);
            // Immediate children only. Do not follow a config include, execute PHP or crawl uploads.
            foreach (string root in files.Glob(Path.Combine(parent, "*")))
            {
                token.ThrowIfCancellationRequested();
                if (!AnalysisRequest.ValidRoot(root) || !roots.Add(root))
                {
                    continue;
                }
                string? text = files.Read(Path.Combine(root, "wp-config.php"));
                if (text is null)
                {
                    continue;
                }
                if (scan._plans.Count >= MaxSites)
                {
                    scan._incomplete = true;
                    break;
                }
                scan.Site(root, text, false);
            }
            scan._incomplete |= files.Incomplete;
        }
        if (request.Dovecot is { } config)
        {
            string root = Path.TrimEndingDirectorySeparator(config);
            var files = new AppFiles(root, token);
            var definition = DovecotConfig.Parse(root, files.Read, files.Glob);
            scan.Add(definition, files.Incomplete);
        }
        return scan;
    }

    private void Site(string root, string? text, bool incomplete)
    {
        Add(ProfileDiscovery.Site(root, text), incomplete);
    }

    private void Add(AppDefinition app, bool incomplete, string[]? evidence = null)
    {
        var paths = app.Paths.Where(p => AnalysisRequest.ValidRoot(p.Path)).Distinct().Take(16).ToArray();
        if (incomplete || paths.Length != app.Paths.Distinct().Count())
        {
            _incomplete = true;
            app = app with { Issues = [.. app.Issues, "config_incomplete"] };
        }
        _plans.Add(new(app.Kind, app.Root, paths, app.Database, app.Issues, app.Database is { } db && !app.Issues.Contains("nc_database_unknown") ? Match(db) : null) { Evidence = evidence, Installed = app.Installed });
    }

    internal string[] WithPaths(string[] paths) =>
        [.. paths.Concat(_plans.SelectMany(p => p.Paths).Select(p => p.Path)).Distinct(StringComparer.Ordinal)];

    private AppBinding Match(AppDatabase database)
    {
        string grants = database.Family == "mysql" ? "server_accounts" : "cluster_globals";
        AppBinding Unbound(string reason) => new(reason, null, "not_checked", "not_checked", "unknown", grants);
        if (database.Socket is not null || database.Host == "localhost" || database.Port is null)
        {
            return Unbound("transport_uncertain");
        }
        if (servers is null)
        {
            return Unbound("no_task");
        }
        var matching = servers.Select((server, index) => (server, index))
            .Where(item => AppEndpoints.Matches(database, item.server)).Take(2).ToArray();
        if (matching.Length != 1)
        {
            return Unbound(matching.Length == 0 ? "no_match" : "ambiguous");
        }
        var (server, index) = matching[0];
        return new("configured", index + 1, "not_checked", Selection(server, database.Name, null),
            Scope(server, StringComparer.Ordinal), grants);
    }

    private static string Scope(TaskDatabaseServer server, StringComparer comparer) =>
        server.AllDatabases ? "all" : server.Include.Distinct(comparer).Skip(1).Any() ? "multiple" : "single";

    private static string Selection(TaskDatabaseServer server, string name, StringComparer? comparer)
    {
        IEnumerable<string> names = server.AllDatabases
            ? server.Exclude.Concat(DbTools.SystemDatabases(server.Engine)) : server.Include;
        bool match = names.Contains(name, comparer ?? StringComparer.Ordinal);
        if (!match && comparer is null && DbEngines.IsMySqlFamily(server.Engine) && names.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return "case_unknown";
        }
        return match != server.AllDatabases ? "selected" : "excluded";
    }

    // Reuse the same authorized Inspect result as the task check, before the catalog is discarded.
    // No password or address supplied by an application's configuration is used to connect.
    internal void Observe(int number, TaskDatabaseServer server, DbServerInfo info)
    {
        for (int i = 0; i < _plans.Count; i++)
        {
            var plan = _plans[i];
            if (plan.Binding is not { } binding || binding.Source != number || plan.Database is not { } db)
            {
                continue;
            }

            var comparer = DbTools.NameComparer(server.Engine, info.CaseSensitiveNames);
            _plans[i] = plan with
            {
                Binding = binding with
                {
                    Visibility = info.Databases.Contains(db.Name, comparer) ? "visible" : "not_visible",
                    Selection = Selection(server, db.Name, comparer),
                    Scope = Scope(server, comparer),
                },
            };
        }
    }

    internal AnalysisReport Attach(AnalysisReport report)
    {
        var plans = new List<ApplicationPlan>();
        foreach (var plan in _plans)
        {
            var issues = plan.Issues.ToList();
            // The dump unit is a whole database, even with separate WordPress table prefixes.
            if (plan.Database is { } database && _plans.Any(other => other != plan && other.Database == database))
            {
                issues.Add("shared_database");
            }
            foreach (var path in plan.Paths)
            {
                var fact = report.Storage.Paths.FirstOrDefault(p => p.Path == path.Path);
                if (fact?.Resolved is not { } target || target == "/" || fact.MountId is null ||
                    !report.Storage.Volumes.Any(v => v.MountId == fact.MountId))
                {
                    issues.Add("path_unconfirmed");
                }
            }
            if (plan.Binding is { Source: not null, Visibility: "not_checked" } && request.CheckDatabases)
            {
                issues.Add("probe_incomplete");
            }
            bool blocked = issues.Contains("path_unconfirmed") ||
                request.Discover is not null && issues.Any(code => code is not
                    ("wp_uploads_default" or "mail_template" or "nc_review" or "nc_live" or "shared_database"));
            plans.Add(plan with
            {
                Issues = [.. issues.Distinct(StringComparer.Ordinal)],
                State = blocked ? "blocked" : "review",
            });
        }
        var review = new ApplicationReview([.. request.WordPress.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            request.Sites, request.Dovecot, _incomplete, [.. plans])
        {
            Discover = request.Discover,
            SearchRoots = request.Discover is { } selected ? ApplicationDiscovery.Roots(selected) : null,
            SearchWarnings = _searchWarnings,
        };
        return report with { Applications = review, Mode = request.CheckDatabases ? "database_check" : "application_config" };
    }
}
