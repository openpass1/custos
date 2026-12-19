using System.Globalization;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service.Agent;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    internal static ApplicationPresetRequest? ParsePreset(string[] args)
    {
        if (args is ["list"])
        {
            return new("list");
        }
        if (args is ["remove", var id] && ApplicationPreset.ValidId(id))
        {
            return new("remove") { Id = id };
        }
        if (args is not ["add", ..] || args.Length % 2 == 0)
        {
            return null;
        }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var folders = new List<string>();
        for (int i = 1; i < args.Length; i += 2)
        {
            string flag = args[i], value = args[i + 1];
            if (flag == "--to")
            {
                folders.Add(value);
            }
            else if (flag is not ("--name" or "--engine" or "--host" or "--port" or "--database" or "--account" or "--tools")
                || value.StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(flag, value))
            {
                return null;
            }
        }
        if (!values.TryGetValue("--name", out string? name) || !values.TryGetValue("--engine", out string? engine)
            || !values.TryGetValue("--database", out string? database)
            || !int.TryParse(values.GetValueOrDefault("--port"), NumberStyles.None, CultureInfo.InvariantCulture, out int port))
        {
            return null;
        }
        var spec = new ApplicationPresetSpec(name, engine, values.GetValueOrDefault("--host", "127.0.0.1"), port,
            database, [.. folders], values.GetValueOrDefault("--account"), values.GetValueOrDefault("--tools"));
        return ApplicationPreset.Valid(spec) ? new("add") { Spec = spec } : null;
    }

    private static async Task<int> ApplicationPresetAsync(string[] args)
    {
        if (args is [] or ["-h" or "--help" or "help"])
        {
            return Done(LinuxStrings.AppPresetHelp);
        }
        if (args is ["account"])
        {
            return await ApplicationAccountAsync().ConfigureAwait(false);
        }
        if (ParsePreset(args) is not { } request)
        {
            return Fail(LinuxStrings.AppPresetHelp);
        }
        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        var result = await WithProgramPasswordAsync(session, () => session.RequestAsync(ApplicationPresetRequest.Method,
            request, ApplicationPresetJson.Default.ApplicationPresetRequest, ApplicationPresetJson.Default.ApplicationPresetResult))
            .ConfigureAwait(false);
        if (!result.Ok)
        {
            return Fail(result.Code switch
            {
                "database" => LinuxStrings.AppDatabaseError,
                "storage" => LinuxStrings.AppStorageError,
                "changed" => LinuxStrings.AppPlanChanged,
                "busy" => LinuxStrings.AnalyzeBusy,
                "duplicate" => LinuxStrings.AppPresetDuplicate,
                "too_large" => LinuxStrings.AppPresetLimit,
                "bad_request" => LinuxStrings.AppPresetHelp,
                _ => LinuxStrings.AppPlanUnavailable,
            });
        }
        foreach (var item in result.Presets)
        {
            Console.WriteLine($"{item.Id}\t{Terminal(item.Name)}");
        }
        return request.Action switch
        {
            "add" => Done(LinuxStrings.AppPresetAdded),
            "remove" => Done(LinuxStrings.AppPresetRemoved),
            _ when result.Presets.Length == 0 => Done(LinuxStrings.AppPresetEmpty),
            _ => 0,
        };
    }

    private static async Task<int> ApplicationAccountAsync()
    {
        if (Console.IsInputRedirected || Console.IsErrorRedirected)
        {
            return Fail(LinuxStrings.AppPresetTerminal);
        }
        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        if (!session.Hello.IsAdmin)
        {
            return Fail(LinuxStrings.CliForbidden);
        }
        if (!(await session.SnapshotAsync().ConfigureAwait(false)).ApplicationPresetSupported)
        {
            return Fail(LinuxStrings.AppPlanUnavailable);
        }
        if (await UnlockProgramAsync(session).ConfigureAwait(false) is { } problem)
        {
            return Fail(problem);
        }
        string? user = ReadSecret(LinuxStrings.AppPresetUser, Console.Error);
        if (string.IsNullOrWhiteSpace(user) || user.Trim() != user || !AgentService.WizardText(user)
            || ReadSecret(LinuxStrings.AppPresetPassword, Console.Error) is not { Length: > 0 } password)
        {
            return Fail(LinuxStrings.AppPresetCancelled);
        }
        var saved = await session.RequestAsync(PipeProtocol.Methods.CredentialSave,
            new CredentialInput { Credential = new() { Kind = CredentialKinds.Db, User = user }, Password = password },
            IpcJsonContext.Default.CredentialInput, IpcJsonContext.Default.CredentialSaveResult).ConfigureAwait(false);
        return Done(saved.Credential.Id);
    }
}
