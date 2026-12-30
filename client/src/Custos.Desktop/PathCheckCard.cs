using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Gui;
#if CUSTOS_WINFORMS
using CardStrings = Custos.Gui.Strings;
using Describe = Custos.Gui.Ui;
namespace Custos.Gui;
#elif CUSTOS_MAC
using CardStrings = Custos.Mac.Gui.MacStrings;
namespace Custos.Mac.Gui;
#else
using CardStrings = Custos.Desktop.DesktopStrings;
namespace Custos.Desktop;
#endif

internal sealed partial class CardModel
{
    public PathCheckInfo? PathCheck { get; init; }

    // Archive and path shortening can make the path panel unnecessary. The selection still matters.
    public TaskPreviewCard? Preview { get; init; }

    public bool HasPreview => Preview is not null;

    public bool ShortensPaths { get; init; }

    public bool CanConfigurePaths { get; init; }

    public bool IsMirror { get; init; }

    public bool UsesArchive { get; init; }

    private bool HandlesSourcePaths => ShortensPaths || UsesArchive;

    private long PathIssues => (HandlesSourcePaths ? PathCheck?.UnresolvedIssues : PathCheck?.Issues) ?? 0;

    // A partial local preview refers the administrator to the report even when paths are handled.
    private bool CheckIncomplete => PathCheck is { } check && (check.CheckFailed || (check.Incomplete && (HasPreview || !HandlesSourcePaths)));

    public bool HasPathCheck => PathCheck is not null && (!HandlesSourcePaths || NeedsAttention);

    public bool NeedsAttention => PathIssues > 0 || CheckIncomplete;

    public bool ShowPathSettings => CanConfigurePaths && PathCheck is { } check && check.Issues > check.UnresolvedIssues;

    public bool ShowArchiveSettings => CanConfigurePaths && PathIssues > 0;

    public bool HasPathReport => !string.IsNullOrEmpty(PathCheck?.ReportPath);

    public string PathCheckSummary => PathCheck is not { } check ? string.Empty
        : PathIssues > 0 ? Strings.Format(CardStrings.PathCheckIssues, Describe.Number(PathIssues), Describe.Time(check.CheckedAt))
        : Strings.Format(CheckIncomplete ? CardStrings.PathCheckIncomplete : CardStrings.PathCheckClean, Describe.Time(check.CheckedAt));

    public string? PathCheckHelp => PathIssues == 0 ? null
        : IsMirror ? CardStrings.PathCheckMirrorHelp
        : UsesArchive ? CardStrings.PathCheckArchiveHelp
        : ShortensPaths ? CardStrings.PathCheckShorteningHelp
        : CardStrings.PathCheckHelp;

    public bool HasPathCheckHelp => PathCheckHelp is not null;

    public string PathCheckDetails
    {
        get
        {
            if (PathCheck is not { } check)
            {
                return string.Empty;
            }

            // A destination can return a full diagnostic, including the path used by a probe.
            // Keep the card readable. The task journal and report hold the complete results.
            var lines = check.Destinations.Where(line => line.Length is > 0 and <= 96 && !line.Any(char.IsControl)).Take(2);
            if (CheckIncomplete && PathIssues > 0)
            {
                lines = lines.Prepend(CardStrings.PathCheckLimited);
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    public bool HasPathCheckDetails => PathCheckDetails.Length > 0;
}

/// <summary>Only counts go on the card. File names are requested explicitly for this saved task and test.</summary>
internal sealed record TaskPreviewCard(TaskPreviewRequest Request, string Title, string Summary, string Warning)
{
    public bool HasWarning => Warning.Length > 0;

    public static TaskPreviewCard? Create(TaskDefinition task, PathCheckInfo? check, bool isAdmin)
    {
        if (!isAdmin || task.Revision <= 0 || task.Application is not null || check?.Preview is not { } preview
            || string.IsNullOrWhiteSpace(preview.Id))
        {
            return null;
        }

        var counts = new List<string>
        {
            Strings.Format(Strings.TaskPreviewFiles, Describe.Number(preview.SelectedFiles), Describe.Number(preview.ExcludedEntries)),
        };
        if (preview.SelectedDatabases > 0 || preview.MissingDatabases > 0 || task.DbServers.Count > 0)
        {
            counts.Add(Strings.Format(Strings.TaskPreviewDatabases, Describe.Number(preview.SelectedDatabases)));
        }
        counts.Add(Strings.Format(Strings.TaskPreviewTime, Describe.Time(check.CheckedAt)));

        var warnings = new List<string>();
        if (check.CheckFailed || check.Incomplete)
        {
            warnings.Add(check.CheckFailed ? Strings.TaskPreviewFailed : Strings.TaskPreviewIncomplete);
        }
        if (preview.MissingDatabases > 0)
        {
            warnings.Add(Strings.Format(Strings.TaskPreviewMissing, Describe.Number(preview.MissingDatabases)));
        }
        if (preview.SharedVolume)
        {
            warnings.Add(Strings.TaskPreviewShared);
        }
        if (BackupForecast.MixedCaptureWarning(task) is { } warning)
        {
            warnings.Add(warning);
        }

        return new TaskPreviewCard(new TaskPreviewRequest(task.Id, task.Revision, preview.Id),
            Strings.Format(Strings.TaskPreviewTitle, TransferReview.Literal(task.Name)),
            string.Join(Environment.NewLine, counts), string.Join(Environment.NewLine, warnings));
    }

    public Task<string?> ReadAsync(ServiceMonitor monitor, Func<TaskPreviewRequest?> selected)
    {
        var hello = monitor.Status.Hello;
        return ReadAsync(() => hello?.IsAdmin == true && monitor.IsConnected && ReferenceEquals(hello, monitor.Status.Hello)
                && selected() == Request,
            monitor.EnsureUnlockedAsync,
            request => monitor.RequestAsync(PipeProtocol.Methods.TaskPreview, request,
                IpcJsonContext.Default.TaskPreviewRequest, IpcJsonContext.Default.TaskPreviewResult, retryAfterUnlock: false));
    }

    // The selection, task revision, test or service connection can change during either await.
    internal async Task<string?> ReadAsync(Func<bool> current, Func<Task<bool>> unlock, Func<TaskPreviewRequest, Task<TaskPreviewResult>> send)
    {
        if (!current())
        {
            throw new ServiceUnavailableException(Strings.TaskPreviewUnavailable);
        }
        try
        {
            if (!await unlock())
            {
                return null;
            }
            if (current())
            {
                var result = await send(Request);
                if (current() && !string.IsNullOrWhiteSpace(result.Text))
                {
                    return result.Text;
                }
            }
        }
        catch (PasswordNotTypedException)
        {
            return null;
        }
        catch (ServiceUnavailableException)
        {
            // A refusal, old service or expired preview does not expose diagnostic paths in the main window.
        }
        throw new ServiceUnavailableException(Strings.TaskPreviewUnavailable);
    }
}
