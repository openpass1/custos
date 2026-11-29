using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Custos.Mac.Gui;

/// <summary>
/// Keeps a window on its screen: not taller than the part of it the menu bar and the Dock leave, and moved so that
/// its title bar, by which it is dragged, is never above the top of the screen. The same as ScreenFit.cs of the new
/// window of Windows, where a long dialog opened over a window low on the screen went above it and could not be moved.
/// </summary>
internal static class ScreenFit
{
    /// <summary>Before the window is shown over <paramref name="owner"/>: the height it may have on that screen.</summary>
    public static void Limit(Window window, Window owner)
    {
        if ((owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary) is { } screen)
        {
            Cap(window, screen.WorkingArea.Width / screen.Scaling, screen.WorkingArea.Height / screen.Scaling);
        }
    }

    /// <summary>Once the window is open: no taller than its screen, and moved onto the free part of it.</summary>
    public static void Keep(Window window) => window.Opened += (_, _) =>
    {
        if ((window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary) is { } screen)
        {
            Cap(window, screen.WorkingArea.Width / screen.Scaling, screen.WorkingArea.Height / screen.Scaling);
        }

        // After the layout, when the size of the frame is known.
        Dispatcher.UIThread.Post(() => MoveOnto(window), DispatcherPriority.Background);
    };

    private static void Cap(Window window, double width, double height)
    {
        double maxHeight = Math.Floor(height * 0.94);
        double maxWidth = Math.Floor(width);
        window.MinHeight = Math.Min(window.MinHeight, maxHeight);
        window.MinWidth = Math.Min(window.MinWidth, maxWidth);
        window.Height = Math.Min(window.Height, maxHeight);
        window.Width = Math.Min(window.Width, maxWidth);
        // Keep auto-sized dialogs within the work area. Resizable windows can grow again on another display.
        if (window.SizeToContent != SizeToContent.Manual)
        {
            window.MaxHeight = Math.Min(window.MaxHeight, maxHeight);
            window.MaxWidth = Math.Min(window.MaxWidth, maxWidth);
        }
    }

    private static void MoveOnto(Window window)
    {
        if (!window.IsVisible || (window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary) is not { } screen)
        {
            return;
        }

        var area = screen.WorkingArea;
        var frame = window.FrameSize ?? window.ClientSize;
        int width = (int)Math.Ceiling(frame.Width * screen.Scaling);
        int height = (int)Math.Ceiling(frame.Height * screen.Scaling);
        var at = window.Position;
        int x = Math.Max(area.X, Math.Min(at.X, area.Right - width));
        int y = Math.Max(area.Y, Math.Min(at.Y, area.Bottom - height));
        if (x != at.X || y != at.Y)
        {
            window.Position = new PixelPoint(x, y);
        }
    }
}
