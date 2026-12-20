using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Core.Json;
using Custos.Core.Model;
using Custos.Core.Text;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static async Task<int> SettingsAsync(string[] args)
    {
        if (args is ["help" or "--help" or "-h"])
        {
            return Done(LinuxStrings.CliSettingsHelp);
        }

        if (ParseSettings(args) is not { } patch)
        {
            return Fail(LinuxStrings.CliSettingsHelp);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        if (args.Length != 0)
        {
            await WithProgramPasswordAsync(session, () => session.RequestAsync(AgentService.ServiceSettingsMethod, patch,
                ConfigJsonContext.Default.JsonElement, IpcJsonContext.Default.OkResult)).ConfigureAwait(false);
        }

        var settings = (await session.SnapshotAsync().ConfigureAwait(false)).Settings;
        return Done(LinuxStrings.Format(LinuxStrings.CliSettingsReport,
            Terminal(settings.Language), Terminal(settings.DefaultLogLevel), Terminal(settings.ProcessPriority),
            settings.LogRetentionDays, settings.HistoryRetentionDays, settings.DebugLogging ? "on" : "off"));
    }

    internal static JsonElement? ParseSettings(string[] args)
    {
        if (args.Length % 2 != 0)
        {
            return null;
        }

        var patch = new JsonObject();
        for (int i = 0; i < args.Length; i += 2)
        {
            string value = args[i + 1];
            string? name = args[i] switch
            {
                "--language" when value is "auto" or "ru" or "en" => "language",
                "--log-level" when value is LogLevels.Summary or LogLevels.Files => "default_log_level",
                "--priority" when value is "low" or "normal" => "process_priority",
                "--debug" when value is "on" or "off" => "debug_logging",
                "--log-days" => "log_retention_days",
                "--history-days" => "history_retention_days",
                _ => null,
            };
            if (name is null || patch.ContainsKey(name))
            {
                return null;
            }

            if (name is "log_retention_days" or "history_retention_days")
            {
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int days) || days is < 1 or > 3650)
                {
                    return null;
                }
                patch[name] = days;
            }
            else if (name == "debug_logging")
            {
                patch[name] = value == "on";
            }
            else
            {
                patch[name] = value;
            }
        }

        return JsonElement.Parse(patch.ToJsonString());
    }

    private static async Task<int> HistoryAsync(string[] args)
    {
        if (args is ["help" or "--help" or "-h"])
        {
            return Done(LinuxStrings.CliHistoryHelp);
        }

        bool problems = args is [_, .., "--problems"];
        string[] fields = problems ? args[..^1] : args;
        int limit = 20;
        if (fields is not ([_] or [_, "-n", _]) || string.IsNullOrWhiteSpace(fields[0])
            || fields.Length == 3 && (!int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit is < 1 or > HistoryRequest.Page))
        {
            return Fail(LinuxStrings.CliHistoryHelp);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        var task = await session.FindTaskAsync(fields[0]).ConfigureAwait(false);
        var request = new HistoryRequest { TaskId = task.Id, Limit = limit, ProblemsOnly = problems };
        var history = await session.RequestAsync(PipeProtocol.Methods.HistoryGet, request,
            IpcJsonContext.Default.HistoryRequest, IpcJsonContext.Default.HistoryResult).ConfigureAwait(false);
        foreach (var run in history.Runs)
        {
            Console.WriteLine($"{Time(run.StartedAt)}  {Terminal(run.RunId)}  {Terminal(Words.Status(run.Status))}");
        }

        return Done(history.Runs.Count == 0 ? LinuxStrings.CliHistoryEmpty : LinuxStrings.CliHistoryHint);
    }

    private static async Task<int> RunLogAsync(string[] args)
    {
        if (args is ["help" or "--help" or "-h"])
        {
            return Done(LinuxStrings.CliHistoryHelp);
        }

        if (args is not (["--run", _] or ["--run", _, "--problems"]) || !Guid.TryParseExact(args[1], "D", out var id))
        {
            return Fail(LinuxStrings.CliHistoryHelp);
        }

        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        var request = new RunLogRequest
        {
            RunId = id.ToString("D"),
            Level = args.Length == 3 ? LogFilterLevels.Problems : LogFilterLevels.All,
        };
        var result = await session.RequestAsync(PipeProtocol.Methods.RunLog, request,
            IpcJsonContext.Default.RunLogRequest, IpcJsonContext.Default.RunLogResult).ConfigureAwait(false);
        if (!result.Found)
        {
            return Fail(LinuxStrings.Format(LinuxStrings.CliHistoryGone, result.RetentionDays));
        }

        foreach (var line in result.Lines)
        {
            Console.WriteLine(Terminal(LogText.Format(line.Time, line.Level, null, line.Text)));
        }

        return Done(LinuxStrings.Format(LinuxStrings.CliHistoryLines, result.Lines.Count, result.Matched));
    }
}
