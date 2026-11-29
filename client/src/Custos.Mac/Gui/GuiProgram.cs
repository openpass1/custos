using Avalonia;
using Avalonia.Media;
using Custos.Core;
using Custos.Core.Updates;
using Custos.Gui;
using Custos.Service.Platform;

namespace Custos.Mac.Gui;

/// <summary>The window and the icon in the menu bar.</summary>
internal static class GuiProgram
{
    /// <summary><c>Custos [--demo] [--tray]</c>: <c>--demo</c> shows made-up tasks without the service (for the
    /// pictures of CI); <c>--tray</c> starts from the menu bar launch agent at login or after an update.</summary>
    public static int Run(string[] args)
    {
        App.Demo = args.Contains("--demo", StringComparer.Ordinal);
        App.StartHidden = args.Contains("--tray", StringComparer.Ordinal);
        if (OperatingSystem.IsMacOS())
        {
            // The window size and the columns of this user, where Mac programs keep theirs (not ~/.config).
            UiState.Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "CUSTOS");
            if (App.StartHidden && App.IsInstalled && ShouldReopen(UiState.Load().MacOpenWindowVersion, CustosInfo.Version))
            {
                App.StartHidden = false;
            }
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }

    internal static bool ShouldReopen(string? previous, string installed) => previous is not null
        && ProgramReleases.IsNewer(installed, previous);

    /// <summary>Also used by the XAML previewer of an IDE.</summary>
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .With(new FontManagerOptions { DefaultFamilyName = Fonts.Roboto })
        .With(new MacOSPlatformOptions { ShowInDock = !App.StartHidden })
        .LogToTrace();
}

/// <summary>The font of the window: Roboto, carried inside the program (Assets/Fonts, Apache 2.0).</summary>
internal static class Fonts
{
    public const string Roboto = "avares://Custos/Assets/Fonts#Roboto";
}
