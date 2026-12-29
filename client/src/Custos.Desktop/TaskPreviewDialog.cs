using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Custos.Gui;

#if CUSTOS_MAC
namespace Custos.Mac.Gui;
#else
namespace Custos.Desktop;
#endif

/// <summary>Local, read-only view of the last test. Never open a file from a path in the report.</summary>
internal sealed class TaskPreviewDialog : Window
{
    internal TaskPreviewDialog(string title, string text)
    {
        Title = title;
        Width = 840;
        Height = 580;
        MinWidth = 360;
        MinHeight = 260;
        ShowInTaskbar = false;
        CanMinimize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Classes.Add("surface");

        var close = Ui.Filled(Strings.ButtonClose, Close);
        close.IsCancel = true;
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new Thickness(0, 12, 0, 0);
        DockPanel.SetDock(close, Dock.Bottom);
        var heading = new TextBlock
        {
            Text = title,
            Classes = { "headline" },
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 12),
        };
        DockPanel.SetDock(heading, Dock.Top);
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14) },
        };
        Content = new DockPanel
        {
            Margin = new Thickness(20, 16),
            Children = { heading, close, new Border { Classes = { "pane" }, Child = scroll } },
        };
        ScreenFit.Keep(this);
#if !CUSTOS_MAC
        Opened += (_, _) => TitleBar.Paint(this);
        ActualThemeVariantChanged += (_, _) => TitleBar.Paint(this);
#endif
    }

    public static async Task ShowAsync(MainWindow owner, MainViewModel vm)
    {
        if (vm.Card?.Preview is not { } card)
        {
            return;
        }
        var text = await card.ReadAsync(vm.Monitor, () => owner.IsVisible ? vm.Card?.Preview?.Request : null);
        if (text is null)
        {
            return;
        }
        var dialog = new TaskPreviewDialog(card.Title, text);
        ScreenFit.Limit(dialog, owner);
        await dialog.ShowDialog(owner);
    }
}
