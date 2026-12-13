using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Linux.Cli;

internal static partial class Commands
{
    private static async Task<int> TaskPathsAsync(string[] args)
    {
        if (args is ["--help" or "-h"])
        {
            return Done(LinuxStrings.CliPathsHelp);
        }

        if (args is not ([_] or [_, "--shorten", "on" or "off"]) || string.IsNullOrWhiteSpace(args[0]))
        {
            return Fail(LinuxStrings.CliPathsHelp);
        }

        string name = args[0];
        await using var session = await Session.OpenAsync().ConfigureAwait(false);
        var task = await session.FindTaskAsync(name).ConfigureAwait(false);

        bool? requested = args.Length == 3 ? args[2] == "on" : null;
        bool applicable = task.BackupType != BackupTypes.Mirror && task.Archive.Format == ArchiveFormats.None
            && task.Sources.Any(s => s.Kind is SourceKinds.Folder or SourceKinds.File or SourceKinds.Unc)
            && !task.Sources.Any(s => s.Kind == SourceKinds.Ssh)
            && task.Destinations.Any(d => DestinationKinds.IsFileSystem(d.Kind));
        if (!applicable && requested != false)
        {
            string reason = LinuxStrings.Format(LinuxStrings.CliPathsUnsupported, task.Name);
            return requested is true ? Fail(reason) : Done(PathSetting(task) + Environment.NewLine + reason);
        }

        if (requested is bool shorten && shorten != task.Layout.ShortenIncompatiblePaths)
        {
            task.Layout.ShortenIncompatiblePaths = shorten;
            var result = await WithProgramPasswordAsync(session, () => session.RequestAsync(PipeProtocol.Methods.TaskSave,
                new TaskSaveRequest { Task = task, BaseRevision = task.Revision, PreserveUnassignedProfile = true },
                IpcJsonContext.Default.TaskSaveRequest, IpcJsonContext.Default.TaskSaveResult)).ConfigureAwait(false);
            task = result.Task;
        }

        return Done(PathSetting(task));
    }

    private static string PathSetting(TaskDefinition task) => LinuxStrings.Format(
        task.Layout.ShortenIncompatiblePaths ? LinuxStrings.CliPathsOn : LinuxStrings.CliPathsOff, task.Name);
}
