using System.Globalization;
using System.Text;
using System.Text.Json;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static async Task<int> AnalyzeAsync(string[] args)
    {
        if (args is ["-h" or "--help" or "help"])
        {
            return Done(LinuxStrings.AnalyzeUsage);
        }

        if (ParseAnalysis(args) is not { } options)
        {
            return Fail(LinuxStrings.AnalyzeUsage);
        }

        var (request, task, check, compare, json) = options;
        var baseline = compare is null ? null : ApplicationComparison.Load(compare);
        if (compare is not null && (baseline?.Applications is not { } review || !ApplicationComparison.SameScope(request, review)))
        {
            return Fail(LinuxStrings.AppBadBaseline);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        if (task is not null)
        {
            var saved = await session.FindTaskAsync(task).ConfigureAwait(false);
            request = request with { TaskId = saved.Id, Revision = saved.Revision, CheckDatabases = check };
        }
        var report = await WithProgramPasswordAsync(session, () => session.RequestAsync(AnalysisRequest.Method,
            request, AnalysisJson.Default.AnalysisRequest, AnalysisJson.Default.AnalysisReport)).ConfigureAwait(false);
        if (request.HasApplications && (report.Applications is not { } apps || !ApplicationComparison.SameScope(request, apps)))
        {
            return Fail(LinuxStrings.AppUnavailable);
        }
        if (baseline is not null)
        {
            report = ApplicationComparison.Compare(baseline, report);
        }
        return Done(json ? JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport) : FormatAnalysis(report));
    }

    internal sealed record AnalysisOptions(AnalysisRequest Request, string? Task, bool Check, string? Compare, bool Json);

    internal static AnalysisOptions? ParseAnalysis(string[] args)
    {
        bool json = false;
        bool check = false;
        string? task = null;
        string? sqlite = null;
        var paths = new List<string>();
        var wordpress = new List<string>();
        List<string>? discover = null;
        string? sites = null;
        string? dovecot = null;
        string? compare = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--discover":
                    // A bare flag selects the agent's defaults. Never broaden a list of explicit roots.
                    bool explicitRoot = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
                    if (discover is not null && (!explicitRoot || discover.Count == 0))
                    {
                        return null;
                    }
                    discover ??= [];
                    if (explicitRoot)
                    {
                        discover.Add(args[++i]);
                    }
                    break;
                case "--wordpress" when i + 1 < args.Length:
                    wordpress.Add(args[++i]);
                    break;
                case "--sites" when sites is null && i + 1 < args.Length:
                    sites = args[++i];
                    break;
                case "--dovecot" when dovecot is null && i + 1 < args.Length:
                    dovecot = args[++i];
                    break;
                case "--compare" when compare is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    compare = args[++i];
                    break;
                case "--json" when !json:
                    json = true;
                    break;
                case "--task" when task is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    task = args[++i].Trim();
                    break;
                case "--sqlite" when sqlite is null && i + 1 < args.Length:
                    sqlite = args[++i];
                    break;
                case "--check-db" when !check:
                    check = true;
                    break;
                case "--path" when i + 1 < args.Length:
                    paths.Add(args[++i]);
                    break;
                default:
                    return null;
            }
        }

        var request = new AnalysisRequest([.. paths])
        {
            SqliteFile = sqlite, WordPress = [.. wordpress], Sites = sites, Dovecot = dovecot,
            Discover = discover?.ToArray(),
        };
        if (!request.IsValid() || compare is not null && (!request.HasApplications || string.IsNullOrWhiteSpace(compare))
            || task is "" || check && task is null || sqlite is not null && task is not null)
        {
            return null;
        }
        return new(request, task, check, compare, json);
    }

    // A reference report may also contain arbitrary terminal control characters.
    private static string Terminal(string value) => string.Concat(value.Select(c => char.GetUnicodeCategory(c) is
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? '?' : c));

    internal static string FormatAnalysis(AnalysisReport report)
    {
        var output = new StringBuilder();
        output.AppendLine(LinuxStrings.Format(LinuxStrings.AnalyzeTitle, Time(report.ObservedAt)));
        output.AppendLine(report.Mode == "database_check" ? LinuxStrings.AnalyzeActiveScope :
            report.Applications is not null ? LinuxStrings.AppScope : LinuxStrings.AnalyzeScope);
        if (report.Applications is { } apps)
        {
            WriteApplications(output, apps, report.Storage);
        }
        if (report.Storage.Scope == "overview")
        {
            output.AppendLine(LinuxStrings.AnalyzeHints);
        }

        foreach (var fact in report.Storage.Paths)
        {
            if (report.Applications is { } review && review.Plans.Any(p => p.Paths.Any(a => a.Path == fact.Path)))
            {
                continue;
            }
            string target = fact.Resolved is not null && fact.Resolved != fact.Path ? " → " + fact.Resolved : "";
            string mount = fact.MountId is { } id ? $" [#{id}]" : "";
            output.AppendLine(CultureInfo.InvariantCulture, $"{Terminal(fact.Path)}{target}{mount} · {FactWords(fact.State)}");
        }

        output.AppendLine().AppendLine(LinuxStrings.AnalyzeVolumes);
        if (report.Storage.State == "unknown")
        {
            output.AppendLine(LinuxStrings.AnalyzeStorageUnknown);
        }

        else if (report.Storage.Volumes.Length == 0)
        {
            output.AppendLine(LinuxStrings.AnalyzeMissing);
        }

        foreach (var volume in report.Storage.Volumes)
        {
            string source = volume.Volume is { } name ? " · " + name : "";
            string budget = volume.BudgetBytes is { } bytes ? " · " + Sizes.Format(bytes) : "";
            output.AppendLine(CultureInfo.InvariantCulture, $"#{volume.MountId} {Terminal(volume.MountPoint)} ({Terminal(volume.FileSystem)}{Terminal(source)})");
            output.AppendLine(CultureInfo.InvariantCulture, $"  {MethodWords(volume.Method)} · {FactWords(volume.Snapshot)} · {FactWords(volume.Reason)}{budget}");
        }

        output.AppendLine().AppendLine(LinuxStrings.AnalyzeDatabases);
        if (report.Databases.State != "found")
        {
            output.AppendLine(FactWords(report.Databases.State));
        }

        foreach (var db in report.Databases.Candidates)
        {
            var addresses = db.TcpPorts.Select(p => $"TCP {p}").Concat(db.UnixSockets.Select(Terminal));
            if (db.Endpoints != "found")
            {
                addresses = addresses.Append(LinuxStrings.AnalyzeUnknown);
            }

            string title = db.Role switch
            {
                "listener" => "Oracle Net Listener",
                "pmon" => "Oracle PMON",
                "process" => LinuxStrings.AnalyzeOracleProcess,
                _ => DbEngines.Title(db.Engine),
            };
            string hint = db.ContainerRuntime is { } runtime ? " · " + LinuxStrings.Format(LinuxStrings.AnalyzeRuntime, Terminal(runtime)) : "";
            output.AppendLine(CultureInfo.InvariantCulture, $"{title} (PID {db.ProcessId}){hint}");
            output.AppendLine("  " + LinuxStrings.Format(LinuxStrings.AnalyzeNamespaces, FactWords(db.NetworkScope), FactWords(db.MountScope)));
            output.AppendLine("  " + string.Join(", ", addresses));
            if (db.NetworkScope == "isolated" || db.MountScope == "isolated")
            {
                output.AppendLine("  " + LinuxStrings.AnalyzeIsolatedHint);
            }
            if (db.Readiness is { } readiness)
            {
                WriteTools(readiness.Tools, LinuxStrings.AnalyzeDefaultUtilities);
                if (readiness.Staging == "not_checked")
                {
                    output.AppendLine("  " + LinuxStrings.AnalyzeStageHint);
                }
            }
        }

        if (report.Databases.Sources is { } sources)
        {
            output.AppendLine().AppendLine(report.Databases.TaskRevision is { } revision
                ? LinuxStrings.Format(LinuxStrings.AnalyzeSources, revision) : LinuxStrings.AnalyzeSqlite);
            if (sources.Length == 0)
            {
                output.AppendLine(LinuxStrings.AnalyzeNoSources);
            }
            foreach (var source in sources)
            {
                var facts = source.Readiness;
                output.AppendLine(CultureInfo.InvariantCulture, $"#{source.Number} {DbEngines.Title(source.Engine)}");
                WriteTools(facts.Tools, LinuxStrings.AnalyzeUtilities);
                output.AppendLine("  " + LinuxStrings.Format(LinuxStrings.AnalyzeConfiguration, FactWords(facts.Configuration)));
                if (facts.Staging != "not_required")
                {
                    string free = facts.FreeBytes is { } count ? " · " + LinuxStrings.Format(LinuxStrings.AnalyzeFree, Sizes.Format(count)) : "";
                    output.AppendLine("  " + LinuxStrings.Format(LinuxStrings.AnalyzeStaging, FactWords(facts.Staging)) + free);
                }
                string version = facts.ServerVersion is { } v ? " " + Terminal(v) : "";
                string selected = facts.SelectedCount is { } n ? $" ({n})" : "";
                output.AppendLine("  " + LinuxStrings.Format(LinuxStrings.AnalyzeProbe, FactWords(facts.Connection) + version,
                    FactWords(facts.Selection) + selected));
            }
        }

        if (report.Databases.Candidates.Length != 0 || report.Databases.Sources is { Length: > 0 })
        {
            output.AppendLine(LinuxStrings.AnalyzeNoExport);
        }

        void WriteTools(DatabaseTools tools, string label)
        {
            string path = tools.Directory is { } dir ? " · " + Terminal(dir) : "";
            string required = tools.Required.Length != 0 ? " · " + Terminal(tools.Required) : "";
            output.AppendLine("  " + LinuxStrings.Format(label, FactWords(tools.State)) + required + path);
        }

        return output.ToString().TrimEnd();
    }

    private static string FactWords(string code) => code switch
    {
        "partial" => LinuxStrings.AnalyzePartial,
        "host" => LinuxStrings.AnalyzeHost,
        "isolated" => LinuxStrings.AnalyzeIsolated,
        "incomplete" => LinuxStrings.AnalyzeIncompleteTools,
        "not_executable" => LinuxStrings.AnalyzeExecutable,
        "embedded" => LinuxStrings.AnalyzeEmbedded,
        "file_found" => LinuxStrings.AnalyzeFileFound,
        "invalid" => LinuxStrings.AnalyzeInvalid,
        "valid" => LinuxStrings.AnalyzeValid,
        "missing_credentials" => LinuxStrings.AnalyzeCredentials,
        "agent_only" => LinuxStrings.AnalyzeAgentOnly,
        "no_space" => LinuxStrings.AnalyzeNoFreeSpace,
        "budget_exhausted" => LinuxStrings.AnalyzeBudgetExhausted,
        "timeout" => LinuxStrings.AnalyzeProbeTimeout,
        "failed" => LinuxStrings.AnalyzeFailed,
        "verified" => LinuxStrings.AnalyzeVerified,
        "visible" => LinuxStrings.AnalyzeVisible,
        "empty" => LinuxStrings.AnalyzeEmpty,
        "missing" => LinuxStrings.AnalyzeMissingSelection,
        "found" => LinuxStrings.AnalyzeFound,
        "not_found" => LinuxStrings.AnalyzeMissing,
        "unsupported" => LinuxStrings.CliSnapUnsupported,
        "link_limit" => LinuxStrings.AnalyzeLinkLimit,
        "blocked" => LinuxStrings.AnalyzeBlocked,
        "review" => LinuxStrings.AnalyzeReview,
        "eligible" => LinuxStrings.AnalyzeEligible,
        "non_local" => LinuxStrings.AnalyzeExternal,
        "zfs_bind" => LinuxStrings.AnalyzeBind,
        "tool_missing" => LinuxStrings.AnalyzeTool,
        "subvolumes_unverified" => LinuxStrings.AnalyzeBtrfs,
        "pool_unverified" => LinuxStrings.AnalyzeZfs,
        "lvm_unverified" => LinuxStrings.AnalyzeLvm,
        "plain" => LinuxStrings.AnalyzePlain,
        "snapshot_source" => LinuxStrings.AnalyzeSnapshot,
        "thin_pool_unverified" => LinuxStrings.AnalyzeThin,
        "vg_space" => LinuxStrings.AnalyzeNoSpace,
        "low_space" => LinuxStrings.AnalyzeLowSpace,
        "lvm_metadata" => LinuxStrings.AnalyzeBudget,
        _ => LinuxStrings.AnalyzeUnknown,
    };
}
