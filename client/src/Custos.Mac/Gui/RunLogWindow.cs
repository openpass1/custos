using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Threading;
using Custos.Core.Agent;
using Custos.Core.Ipc;
using Custos.Gui;

namespace Custos.Mac.Gui;

/// <summary>The log of one run, opened from its row in the history.</summary>
internal static class RunLogWindow
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromMinutes(2);

    public static async Task ShowAsync(Window owner, ServiceMonitor monitor, string runId, string taskName, DateTimeOffset started)
    {
        var window = new Window
        {
            Title = Strings.Format(Strings.RunLogTitle, taskName, Describe.Time(started)),
            Width = 1000,
            Height = 640,
            MinWidth = 720,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        ScreenFit.Keep(window);
        var level = Ui.Choice([(LogFilterLevels.All, Strings.LogShowAll), (LogFilterLevels.Problems, Strings.LogShowProblems),
            (LogFilterLevels.Errors, Strings.LogShowErrors)], LogFilterLevels.All, 190);
        var search = Ui.TextBox(null, Strings.LogSearch, 200);
        var lines = new ListBox
        {
            Theme = Ui.Theme("M3List"),
            Margin = new Thickness(4),
        };
        if (Application.Current?.TryFindResource("LogLineTemplate", out object? template) == true)
        {
            lines.ItemTemplate = template as IDataTemplate;
        }

        bool opened = false;
        bool found = false;
        bool copying = false;
        string? path = null;
        int request = 0;
        var note = Ui.Note(string.Empty);
        LogClipboard.Attach(lines, ex => Publish(ex.Message));
        var copyAll = Ui.Outlined(MacStrings.RunLogCopyAll, () => { });
        copyAll.IsEnabled = false;
        copyAll.OnClick(CopyAllAsync, ex => Publish(ex.Message));
        ToolTip.SetTip(copyAll, MacStrings.RunLogCopyAllHelp);
        var top = Ui.Horizontal(level, search, Ui.Outlined(Strings.RunLogRefresh, Reload), copyAll);
        top.Margin = new Thickness(16, 12);
        note.Margin = new Thickness(16, 0, 16, 8);
        var dock = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(note, Dock.Bottom);
        dock.Children.Add(top);
        dock.Children.Add(note);
        dock.Children.Add(new Border { Classes = { "pane" }, Margin = new Thickness(12, 0, 12, 8), Child = lines });
        window.Content = dock;

        var typing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        window.Opened += (_, _) =>
        {
            opened = true;
            Reload();
        };
        window.Closed += (_, _) =>
        {
            opened = false;
            typing.Stop();
        };
        level.SelectionChanged += (_, _) => Reload();
        search.TextChanged += (_, _) =>
        {
            typing.Stop();
            typing.Start();
        };
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                typing.Stop();
                Reload();
            }
        };
        typing.Tick += (_, _) =>
        {
            typing.Stop();
            Reload();
        };
        await window.ShowDialog(owner);

        void Publish(string status)
        {
            if (opened)
            {
                note.Text = path is null ? status : status + "  ·  " + path;
            }
        }

        void Reload()
        {
            if (!opened)
            {
                return;
            }

            int current = ++request;
            var ask = new RunLogRequest
            {
                RunId = runId,
                Level = Ui.Read(level),
                Search = string.IsNullOrWhiteSpace(search.Text) ? null : search.Text.Trim(),
            };
            Safe.Run(async () =>
            {
                var result = await ReadAsync(ask);
                if (!opened || current != request)
                {
                    return;
                }

                found = result.Found;
                path = found ? result.Path : null;
                copyAll.IsEnabled = found && !copying;
                lines.ItemsSource = result.Lines.Select(line => new LogRow(line)).ToList();
                var status = !found ? Strings.Format(Strings.RunLogGone, result.RetentionDays)
                    : result.Matched > result.Lines.Count
                        ? Strings.Format(Strings.RunLogTruncated, Describe.Number(result.Total), Describe.Number(result.Matched), Describe.Number(result.Lines.Count))
                        : Strings.Format(Strings.RunLogCount, Describe.Number(result.Total), Describe.Number(result.Lines.Count));
                Publish(status);
            }, ex =>
            {
                if (current == request)
                {
                    Publish(ex.Message);
                }
            });
        }

        async Task CopyAllAsync()
        {
            if (!found || copying)
            {
                return;
            }

            copying = true;
            copyAll.IsEnabled = false;
            try
            {
                using var log = new MemoryStream();
                long? length = null;
                while (opened && (length is null || log.Length < length))
                {
                    var chunk = await ReadAsync(new RunLogRequest { RunId = runId, Offset = log.Length });
                    if (!chunk.Found)
                    {
                        found = false;
                        path = null;
                        throw new IOException(Strings.Format(Strings.RunLogGone, chunk.RetentionDays));
                    }

                    length ??= chunk.FileLength;
                    if (length is null || chunk.FileLength < length || chunk.LogBytes is null
                        || (chunk.LogBytes.Length == 0 && log.Length < length))
                    {
                        throw new IOException(MacStrings.RunLogCopyIncomplete);
                    }

                    if (length > Array.MaxLength)
                    {
                        throw new IOException(MacStrings.RunLogCopyTooLarge);
                    }

                    log.Write(chunk.LogBytes, 0, (int)Math.Min(chunk.LogBytes.Length, length.Value - log.Length));
                }

                if (opened)
                {
                    log.Position = 0;
                    using var reader = new StreamReader(log);
                    string text = await reader.ReadToEndAsync();
                    if (opened)
                    {
                        await LogClipboard.CopyAsync(window, text);
                        Publish(MacStrings.RunLogCopied);
                    }
                }
            }
            catch (OutOfMemoryException)
            {
                Publish(MacStrings.RunLogCopyTooLarge);
            }
            finally
            {
                copyAll.IsEnabled = found;
                copying = false;
            }
        }

        Task<RunLogResult> ReadAsync(RunLogRequest ask) => monitor.RequestAsync(PipeProtocol.Methods.RunLog,
            ask, IpcJsonContext.Default.RunLogRequest, IpcJsonContext.Default.RunLogResult, ReadTimeout);
    }
}
