using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Custos.Core.Backup;
using Custos.Core.Ipc;
using Custos.Core.Model;
using Custos.Desktop;
using Custos.Gui;
using Custos.Mac.Gui;

namespace Custos.Mac.Shots;

internal static partial class Program
{
    private static void CheckRestoreDumps(RestoreWindow restore, Button start)
    {
        var local = new RestoreSetInfo
        {
            Location = "local", Where = "/Volumes/BACKUP/Accounting",
            Header = new()
            {
                TaskName = "Accounting", SetName = "Accounting-18", RunId = "local-18", StartedAt = DemoData.Now, BackupType = BackupTypes.Full,
                Databases = [new() { Engine = DbEngines.Sqlite, Name = "office", File = "db/sqlite/office.sqlite" }],
            },
        };
        restore.ShowSets(new() { Sets = [local] });
        var sets = restore.GetVisualDescendants().OfType<ListBox>().Single();
        RadioButton Radio(string title) => restore.GetVisualDescendants().OfType<RadioButton>()
            .Single(button => button.Content is TextBlock label && label.Text == title);
        var original = Radio(Strings.RestoreToOriginal);
        var folder = Radio(Strings.RestoreToFolder);
        var target = restore.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "/Users/Shared/Restored");
        var dumps = restore.GetVisualDescendants().OfType<TextBox>().Single(box => box.PlaceholderText == "/Users/Shared/Dumps");
        var note = restore.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == DesktopStrings.RestoreDumpsNote);
        sets.SelectedIndex = 0;
        original.IsChecked = true;
        Pump();
        if (!dumps.IsEffectivelyVisible || !dumps.IsEffectivelyEnabled || !note.IsEffectivelyVisible
            || restore.BuildStartRequest() is not { TargetFolder: null, DumpsFolder: null })
        {
            Failures.Add("restore: SQLite needs an optional separate dump folder in original-place mode");
        }
        CheckQuestion(MacStrings.RestoreSkipDumps);

        dumps.Text = "relative";
        start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
        if (restore.OwnedWindows.Count != 0 || !restore.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == Strings.RestoreChooseTarget))
        {
            Failures.Add("restore: a relative dumps folder must fail before confirmation");
        }

        const string path = "/Users/Shared/Accounting 2026 ";
        dumps.Text = path;
        Pump();
        note.BringIntoView();
        Pump();
        Save(restore, "40-vosstanovlenie-bazy");
        if (restore.BuildStartRequest() is not { TargetFolder: null, DumpsFolder: path, SetRunId: "local-18", Existing: RestoreExisting.Skip })
        {
            Failures.Add("restore: preserve the exact absolute dumps path and selected run");
        }
        CheckQuestion(path + "/db");

        restore.ShowStatus(new RestoreStatusResult { Running = true, JobId = "busy" });
        if (dumps.IsEffectivelyEnabled || restore.BuildStartRequest() is not null)
        {
            Failures.Add("restore: a running job must disable the dumps folder and block a second start");
        }
        restore.ShowStatus(new RestoreStatusResult { JobId = "busy" });

        const string destination = "/Users/Shared/Copy";
        target.Text = destination;
        folder.IsChecked = true;
        Pump();
        if (dumps.IsEffectivelyVisible || !note.IsEffectivelyVisible
            || restore.BuildStartRequest() is not { TargetFolder: destination, DumpsFolder: null })
        {
            Failures.Add("restore: another folder must use its own db subfolder and ignore the hidden field");
        }
        CheckQuestion(destination + "/db");

        original.IsChecked = true;
        dumps.Text = path;
        restore.ShowSets(new()
        {
            Sets =
            [
                new() { Location = "files", Header = new() { TaskName = "Files" } },
                new() { Location = "ssh", Header = new() { TaskName = "SSH", SourceKind = SourceKinds.Ssh, Databases = [new() { Engine = DbEngines.MySql }] } },
                local,
            ],
        });
        sets.SelectedIndex = 0;
        Pump();
        if (dumps.IsEffectivelyVisible || note.IsEffectivelyVisible || restore.BuildStartRequest() is not { TargetFolder: null, DumpsFolder: null })
        {
            Failures.Add("restore: a set of ordinary files must ignore the previous dump destination");
        }
        sets.SelectedIndex = 1;
        Pump();
        if (dumps.IsEffectivelyVisible || note.IsEffectivelyVisible || original.IsEnabled
            || restore.BuildStartRequest() is not { TargetFolder: destination, DumpsFolder: null })
        {
            Failures.Add("restore: SSH databases must follow the remote restore rules");
        }
        sets.SelectedIndex = 2;
        original.IsChecked = true;
        Pump();
        if (!dumps.IsEffectivelyVisible || !string.IsNullOrEmpty(dumps.Text))
        {
            Failures.Add("restore: the dumps folder must be chosen anew after a selection change");
        }
        restore.ShowSets(new());
        folder.IsChecked = true;
        target.Text = string.Empty;

        void CheckQuestion(string expected)
        {
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            var question = restore.OwnedWindows.Single();
            if (!question.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(expected, StringComparison.Ordinal) == true))
            {
                Failures.Add("restore: missing dump destination or warning in the confirmation");
            }
            question.Close(false);
            Pump();
        }
    }
}
