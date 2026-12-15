using Custos.Linux.Profiles;
using Custos.Service.Platform;

namespace Custos.Linux.Analysis;

// A discovery result is evidence for manual review. There is deliberately no task,
// credential, execution request or destination in this API.
internal sealed class ApplicationDiscovery(CancellationToken token)
{
    internal sealed record Finding(AppDefinition Definition, string[] Evidence, bool Incomplete);

    private static readonly string[] Defaults =
        ["/etc/dovecot", "/opt", "/srv/www", "/usr/share/nextcloud", "/var/www", "/var/www/html"];
    private const int MaxRoots = 8;
    private const int MaxCandidates = 128;
    // Pin still checks the actual mount ID for each component against this single inventory.
    private readonly MountTable? _mounts = LinuxInventory.ReadMountTable(token);
    private readonly Dictionary<string, bool> _seen = new(StringComparer.Ordinal);
    private readonly List<Finding> _matches = [];
    private readonly HashSet<string> _warnings = new(StringComparer.Ordinal);
    private ApplicationProfile[] _profiles = [];

    internal static bool ValidRoots(string[] roots) => roots.Length <= MaxRoots
        && roots.All(AnalysisRequest.ValidRoot);

    internal static string[] Roots(string[] selected) => selected.Length == 0 ? [.. Defaults] :
        [.. selected.Select(Path.TrimEndingDirectorySeparator).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    internal string[] Warnings => [.. _warnings.Order(StringComparer.Ordinal)];

    internal IReadOnlyList<Finding> Find(string[] selected)
    {
        // Keep one consistent set of definitions for the whole report. Installed
        // profiles cannot add search roots or make discovery contact a server.
        var installed = InstalledProfiles.Store.Active(out bool incomplete);
        _profiles = [.. ProfileCatalog.All, .. installed];
        if (incomplete)
        {
            _warnings.Add("profile_storage");
        }
        foreach (string root in Roots(selected))
        {
            token.ThrowIfCancellationRequested();
            var files = new AppFiles(root, _mounts, token);
            if (!files.HasDirectory(root))
            {
                // A missing conventional installation location is normal. An explicitly
                // requested but unavailable directory makes the result inconclusive.
                if (selected.Length != 0 || files.Incomplete)
                {
                    _warnings.Add("discovery_partial");
                }
                continue;
            }

            // Do not descend into a recognized site (including its data directory).
            if (!Visit(root))
            {
                foreach (string child in files.ChildDirectories())
                {
                    if (_warnings.Contains("discovery_limit"))
                    {
                        break;
                    }
                    Visit(child);
                }
            }
            if (files.Incomplete)
            {
                _warnings.Add("discovery_partial");
            }
            if (_warnings.Contains("discovery_limit"))
            {
                break;
            }
        }
        return _matches;
    }

    private bool Visit(string root)
    {
        token.ThrowIfCancellationRequested();
        if (_seen.TryGetValue(root, out bool known))
        {
            return known;
        }
        if (_seen.Count >= MaxCandidates)
        {
            _warnings.Add("discovery_limit");
            return true;
        }

        int start = _matches.Count;
        var markers = new AppFiles(root, _mounts, token);
        foreach (var profile in _profiles)
        {
            // Derive the marker from the reviewed operation, never from configuration values.
            string? marker = profile.Discovery switch
            {
                ProfileStep.WordPressConfig => "wp-config.php",
                ProfileStep.DovecotConfig => "dovecot.conf",
                _ => profile.Config?.Path,
            };
            if (marker is null || !markers.HasFile(Path.Combine(root, marker)))
            {
                continue;
            }
            if (Full())
            {
                break;
            }
            var input = new AppFiles(root, _mounts, token);
            var pin = profile.Pin.Publisher is null ? null : profile.Pin;
            try
            {
                if (ProfileDiscovery.Find(profile, root, input) is { } app)
                {
                    string[] evidence = profile.Config?.MarkerDirectory is { } directory ? [marker, directory] : [marker];
                    _matches.Add(new(app with { Installed = pin }, evidence, input.Incomplete));
                }
            }
            catch (ApplicationPlanException)
            {
                // A marker with an unreadable or ambiguous configuration still needs review.
                _matches.Add(new(new(profile.Id, root, [new("config", Path.Combine(root, marker))], null, []) { Installed = pin }, [marker], true));
            }
        }
        bool occ = markers.HasFile(Path.Combine(root, "occ"));
        if ((occ || (markers.HasFile(Path.Combine(root, "version.php"))
            && markers.HasFile(Path.Combine(root, "config/config.php")))) && !Full())
        {
            ReadNextcloud(root, occ);
        }

        if (markers.Incomplete)
        {
            _warnings.Add("discovery_partial");
        }
        if (_matches.Count - start > 1)
        {
            for (int i = start; i < _matches.Count; i++)
            {
                var item = _matches[i];
                _matches[i] = item with { Definition = item.Definition with { Issues = [.. item.Definition.Issues, "discovery_ambiguous"] } };
            }
        }
        return _seen[root] = markers.Incomplete || _matches.Count != start;

        bool Full()
        {
            if (_matches.Count < ApplicationInventory.MaxSites)
            {
                return false;
            }
            _warnings.Add("discovery_limit");
            return true;
        }
    }

    private void ReadNextcloud(string root, bool occ)
    {
        // Inventory accepts partial evidence. Planning independently requires the complete offline layout.
        var input = new AppFiles(root, _mounts, token);
        string? version = input.Read(Path.Combine(root, "version.php"));
        bool config = input.HasFile(Path.Combine(root, "config/config.php"));
        bool identity = version is not null && version.Contains("$OC_VersionCanBeUpgradedFrom", StringComparison.Ordinal)
            && version.Contains("'nextcloud'", StringComparison.Ordinal);
        if (!identity && (!occ || !config))
        {
            if (input.Incomplete)
            {
                _warnings.Add("discovery_partial");
            }
            return;
        }
        List<string> evidence = occ ? ["occ"] : [];
        if (version is not null)
        {
            evidence.Add("version.php");
        }
        if (config)
        {
            evidence.Add("config/config.php");
        }
        string folder = Path.Combine(root, "config");
        bool fragments = input.Glob(Path.Combine(folder, "*.config.php")).Length != 0;
        AppDefinition app;
        if (!occ || !identity || !config || fragments || input.Incomplete)
        {
            // Additional files can override any fact. Do not bind a database or follow
            // a data path taken from only one fragment of the effective configuration.
            app = new("nextcloud", root, [new("config", folder)], null,
                [!occ || !identity ? "nc_unconfirmed_root" : fragments ? "nc_config_fragments" : "nc_config_unsupported"]);
        }
        else
        {
            app = NextcloudConfig.Parse(root, input.Read(Path.Combine(folder, "config.php")));
        }

        var issues = app.Issues.ToList();
        var paths = new List<AppPath>();
        string extra = Path.Combine(root, "custom_apps");
        if (app.Paths.Any(p => p.Role == "apps") && input.HasDirectory(extra))
        {
            paths.Add(new("custom_apps", extra));
        }
        foreach (var path in app.Paths)
        {
            var location = new AppFiles(path.Path, _mounts, token);
            if (!location.HasDirectory(path.Path))
            {
                if (location.Incomplete)
                {
                    // In particular, do not hand a symlink to the general storage resolver.
                    issues.Add("nc_path_unsafe");
                    continue;
                }
                issues.Add("path_unconfirmed");
            }
            else if (path.Role == "data" && !location.HasFile(Path.Combine(path.Path, ".ncdata")))
            {
                issues.Add("nc_data_marker");
            }
            paths.Add(path);
        }
        _matches.Add(new(app with { Paths = [.. paths], Issues = [.. issues] }, [.. evidence], input.Incomplete));
    }
}
