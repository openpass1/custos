using Avalonia.Controls;
using Avalonia.VisualTree;
using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Gui;

namespace Custos.Desktop.Shots;

internal static class TaskPreviewCheck
{
    internal static bool Run(Action<Window, string> capture)
    {
        var task = new TaskDefinition { Name = "Documents", Revision = 7 };
        var check = new PathCheckInfo { CheckedAt = DemoData.Now };
        bool oldService = TaskPreviewCard.Create(task, check, isAdmin: true) is null;
        check.Preview = new TaskPreviewSummary("test-1", 27, 8, 3, 0, SharedVolume: false);
        bool restricted = TaskPreviewCard.Create(task, check, isAdmin: false) is null;
        var preview = TaskPreviewCard.Create(task, check, isAdmin: true)!;
        CardModel Card(bool archive) => new()
        {
            Name = task.Name, TaskId = task.Id, Subtitle = string.Empty, Rows = [], PathCheck = check,
            UsesArchive = archive, ShortensPaths = !archive, Preview = TaskPreviewCard.Create(task, check, isAdmin: true),
        };
        bool alwaysVisible = Card(true) is { HasPreview: true, HasPathCheck: false }
            && Card(false) is { HasPreview: true, HasPathCheck: false } && !preview.HasWarning
            && preview.Summary.Contains(Strings.Format(Strings.TaskPreviewFiles, "27", "8"), StringComparison.Ordinal)
            && preview.Summary.Contains(Strings.Format(Strings.TaskPreviewDatabases, "3"), StringComparison.Ordinal);
        task.Sources = [new TaskSource { Path = "Documents" }];
        task.DbServers = [new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = "orders.db" }];
        check.Preview = check.Preview with { SharedVolume = true, SelectedDatabases = 0, MissingDatabases = 2 };
        check.Incomplete = true;
        check.ReportPath = "path-check.txt";
        var archive = Card(true);
        string warnings = archive.Preview!.Warning;
        bool report = archive is { HasPathCheck: true, NeedsAttention: true, HasPathReport: true };
        check.CheckFailed = true;
        bool warning = report
            && warnings.Contains(Messages.MixedCaptureScope, StringComparison.Ordinal)
            && warnings.Contains(Strings.TaskPreviewShared, StringComparison.Ordinal)
            && warnings.Contains(Strings.Format(Strings.TaskPreviewMissing, "2"), StringComparison.Ordinal)
            && warnings.Contains(Strings.TaskPreviewIncomplete, StringComparison.Ordinal)
            && Card(false).Preview!.Warning.Contains(Strings.TaskPreviewFailed, StringComparison.Ordinal);

        var text = string.Join(Environment.NewLine, Enumerable.Range(1, 120).Select(i => $"Documents/{i}/sample.txt"));
        bool protectedRead = CheckRead(preview, text);
        var dialog = new TaskPreviewDialog(preview.Title, text);
        dialog.Show();
        Program.Pump();
        capture(dialog, "task-preview");
        var scroll = dialog.GetVisualDescendants().OfType<ScrollViewer>().Single();
        bool complete = scroll.Extent.Height > scroll.Viewport.Height && scroll.Content is SelectableTextBlock block && block.Text == text;
        dialog.Close();
        Console.WriteLine($"Task preview: old={oldService}, restricted={restricted}, visible={alwaysVisible}, warnings={warning}, guarded={protectedRead}, scroll={complete}.");
        return oldService && restricted && alwaysVisible && warning && protectedRead && complete;
    }

    private static bool CheckRead(TaskPreviewCard card, string text)
    {
        int calls = 0;
        bool current = true;
        Task<TaskPreviewResult> Send(TaskPreviewRequest request)
        {
            calls++;
            return Task.FromResult(new TaskPreviewResult(request == card.Request && request is { Revision: 7, PreviewId: "test-1" } ? text : ""));
        }

        bool Blocked(Func<Task<bool>> unlock, Func<TaskPreviewRequest, Task<TaskPreviewResult>> send)
        {
            try
            {
                card.ReadAsync(() => current, unlock, send).GetAwaiter().GetResult();
                return false;
            }
            catch (ServiceUnavailableException ex)
            {
                return ex.Message == Strings.TaskPreviewUnavailable;
            }
        }

        bool cancelled = card.ReadAsync(() => current, () => Task.FromResult(false), Send).GetAwaiter().GetResult() is null;
        bool changed = Blocked(() => { current = false; return Task.FromResult(true); }, Send) && calls == 0;
        current = true;
        bool refused = Blocked(() => Task.FromResult(true), _ => throw new ServiceUnavailableException("private path"));
        bool obsolete = Blocked(() => Task.FromResult(true), request => { current = false; return Send(request); });
        current = true;
        string? result = card.ReadAsync(() => current, () => Task.FromResult(true), Send).GetAwaiter().GetResult();
        return cancelled && changed && refused && obsolete && calls == 2 && result == text;
    }
}
