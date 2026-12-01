using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;

namespace Custos.Mac.Gui;

internal static class LogClipboard
{
    public static void Attach(ListBox list, Action<Exception> failed)
    {
        var copyModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        list.SelectionMode = SelectionMode.Multiple;
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = MacStrings.LogCopyLine, InputGesture = new KeyGesture(Key.C, copyModifier) };
        menu.Items.Add(copy);
        list.ContextRequested += (sender, args) =>
        {
            var source = args.Source as Control;
            var item = source as ListBoxItem ?? source?.FindAncestorOfType<ListBoxItem>();
            if (item?.DataContext is LogRow row)
            {
                if (list.SelectedItems?.Contains(row) != true)
                {
                    list.SelectedItem = row;
                }
            }
            else if (args.TryGetPosition(list, out _))
            {
                return;
            }

            if (list.SelectedItem is LogRow)
            {
                args.Handled = true;
                copy.Header = list.SelectedItems?.Count > 1 ? MacStrings.LogCopySelected : MacStrings.LogCopyLine;
                menu.Open((Control?)item ?? list);
            }
        };
        copy.Click += (_, _) => CopySelected();
        list.KeyDown += (_, args) =>
        {
            if (args.Key == Key.C && args.KeyModifiers == copyModifier && list.SelectedItem is LogRow)
            {
                args.Handled = true;
                CopySelected();
            }
        };

        void CopySelected()
        {
            if (list.SelectedItems is { Count: > 0 } selected)
            {
                var rows = selected.OfType<LogRow>().ToHashSet();
                string text = string.Join(Environment.NewLine, list.Items.OfType<LogRow>().Where(rows.Contains).Select(row => row.CopyText()));
                Safe.Run(() => CopyAsync(list, text), failed);
            }
        }
    }

    public static Task CopyAsync(Control owner, string text)
    {
        var clipboard = TopLevel.GetTopLevel(owner)?.Clipboard
            ?? throw new InvalidOperationException(MacStrings.LogCopyUnavailable);
        return clipboard.SetTextAsync(text);
    }
}
