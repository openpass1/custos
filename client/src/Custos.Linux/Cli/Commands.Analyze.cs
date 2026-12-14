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

        bool json = false;
        var paths = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json" when !json:
                    json = true;
                    break;
                case "--path" when i + 1 < args.Length:
                    paths.Add(args[++i]);
                    break;
                default:
                    return Fail(LinuxStrings.AnalyzeUsage);
            }
        }

        var request = new AnalysisRequest([.. paths]);
        if (!request.IsValid())
        {
            return Fail(LinuxStrings.AnalyzeUsage);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        var report = await WithProgramPasswordAsync(session, () => session.RequestAsync(AnalysisRequest.Method,
            request, AnalysisJson.Default.AnalysisRequest, AnalysisJson.Default.AnalysisReport)).ConfigureAwait(false);
        return Done(json ? JsonSerializer.Serialize(report, AnalysisJson.Default.AnalysisReport) : FormatAnalysis(report));
    }

    internal static string FormatAnalysis(AnalysisReport report)
    {
        // Mount names can contain arbitrary control characters. Keep each fact on one terminal line.
        static string Terminal(string value) => string.Concat(value.Select(c => char.IsControl(c) ? '?' : c));
        var output = new StringBuilder();
        output.AppendLine(LinuxStrings.Format(LinuxStrings.AnalyzeTitle, Time(report.ObservedAt)));
        output.AppendLine(LinuxStrings.AnalyzeScope);
        if (report.Storage.Scope == "overview")
        {
            output.AppendLine(LinuxStrings.AnalyzeHints);
        }

        foreach (var fact in report.Storage.Paths)
        {
            string target = fact.Resolved is not null && fact.Resolved != fact.Path ? " → " + fact.Resolved : "";
            string mount = fact.MountId is { } id ? $" [#{id}]" : "";
            output.AppendLine(CultureInfo.InvariantCulture, $"{fact.Path}{target}{mount} · {FactWords(fact.State)}");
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
            var addresses = db.TcpPorts.Select(p => $"TCP {p}").Concat(db.UnixSockets);
            if (db.Endpoints != "found")
            {
                addresses = addresses.Append(LinuxStrings.AnalyzeUnknown);
            }

            string title = db.Role switch
            {
                "listener" => "Oracle Net Listener",
                "pmon" => "Oracle PMON",
                _ => DbEngines.Title(db.Engine),
            };
            output.AppendLine(CultureInfo.InvariantCulture, $"{title} (PID {db.ProcessId}) · {string.Join(", ", addresses)}");
        }

        return output.ToString().TrimEnd();
    }

    private static string FactWords(string code) => code switch
    {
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
