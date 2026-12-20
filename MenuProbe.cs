using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;

namespace Custos.Desktop;

internal sealed partial class App
{
    // Test harness only. A copy of the demo window runs on an isolated interactive Windows runner.
    private async void ObserveMenus(MainWindow window)
    {
        if (!Demo || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("CUSTOS_MENU_PROBE") is not { } output)
            return;

        try
        {
            await Task.Delay(17000);
            if (window.IsVisible) throw new Exception("No cold tray start");
            ShowWindow();
            await Task.Delay(2000);
            if (!window.IsVisible) throw new Exception("Tray activation failed");

            var settings = window.FindControl<Button>("SettingsButton")!;
            var menu = (Flyout)settings.Flyout!;
            menu.ShowAt(settings);
            await Task.Delay(1000);
            var theme = window.FindControl<StackPanel>("ThemeMenu")!;
            if (!menu.IsOpen || theme.Bounds.Height <= 0) throw new Exception("Empty settings menu");
            var dark = theme.Children.OfType<RadioButton>().ElementAt(2);
            dark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(900);
            if (menu.IsOpen || window.ActualThemeVariant != ThemeVariant.Dark) throw new Exception("Dark theme not applied");

            window.Width = 860;
            await Task.Delay(600);
            var list = window.FindControl<ListBox>("TaskList")!;
            var flyout = (Flyout)list.ContextFlyout!;
            flyout.ShowAt(list);
            await Task.Delay(1000);
            if (!flyout.IsOpen) throw new Exception("No context menu");
            var all = ((Panel)flyout.Content!).Children.OfType<Button>().First(b => b.Tag is "all");
            all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(900);
            if (flyout.IsOpen || window.ViewModel.Tasks.Count == 0 || window.ViewModel.Selection.Count != window.ViewModel.Tasks.Count)
                throw new Exception("Task context selection failed");

            window.Width = 1180;
            window.Close();
            await Task.Delay(900);
            if (window.IsVisible) throw new Exception("No tray after close");
            ShowWindow();
            await Task.Delay(1700);
            if (!window.IsVisible || window.Bounds.Width < 600) throw new Exception("No restored window");
            File.WriteAllText(output, "PASS settings menu, dark theme, compact resize, context menu, selection, tray, restore");
        }
        catch (Exception ex)
        {
            File.WriteAllText(output, ex.ToString());
        }
    }
}
