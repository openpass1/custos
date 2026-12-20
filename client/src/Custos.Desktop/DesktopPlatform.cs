using Avalonia.Controls;
using Custos.Core;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>The states the tray icon (the menu bar icon on macOS) shows, as the tray icons of Custos.exe.</summary>
internal enum TrayState
{
    Ok,
    Running,
    Warning,
    Error,
    Down,
}

internal enum SystemServiceAction
{
    Start,
    Stop,
    Restart,
}

/// <summary>
/// What the windows need from the operating system: set by the program (Custos.exe on Windows) before the window
/// opens. This base class does nothing, which is what the pictures of CI and the tests need.
/// </summary>
internal class DesktopPlatform
{
    public static DesktopPlatform Current { get; set; } = new();

    /// <summary>The platform has a tray in this desktop session.</summary>
    public virtual bool UsesTray => true;

    /// <summary>Closing the main window leaves the interface available in the tray.</summary>
    public virtual bool KeepsWindowInTray => UsesTray;

    /// <summary>The host supports task editing, restore, settings and updates from the interface.</summary>
    public virtual bool SupportsManagement => true;

    public virtual bool SupportsSettings => SupportsManagement;

    public virtual bool SupportsTaskManagement => SupportsManagement;

    public virtual bool SupportsRestore => SupportsManagement;

    public virtual bool SupportsCloudAccounts => SupportsManagement;

    public virtual bool SupportsBackupControls => !CustosEdition.IsLegacy;

    /// <summary>The icon of the tray for a state; null = no icon at all.</summary>
    public virtual WindowIcon? TrayIcon(TrayState state) => null;

    /// <summary>The name of the theme that follows the system: «Как в Windows».</summary>
    public virtual string ThemeAuto => Strings.ThemeAuto;

    /// <summary>The tray can request service operations with the operating system's authorization.</summary>
    public virtual bool ControlsSystemService => false;

    public virtual (bool Start, bool Stop) ServiceActions() => (true, true);

    public virtual Task<bool> ControlSystemServiceAsync(SystemServiceAction action) => throw new NotSupportedException();

    /// <summary>Open a locally selected profile package for reading in the desktop process.</summary>
    public virtual Stream OpenProfile(string path) => throw new PlatformNotSupportedException();

    /// <summary>The names of the services of this computer, for an event that stops or starts one.</summary>
    public virtual IReadOnlyList<string> ServiceNames() => [];
}

/// <summary>The font of the windows: Roboto, carried inside the program (Assets/Fonts, Apache 2.0).</summary>
internal static class Fonts
{
    public const string Roboto = "avares://Custos.Desktop/Assets/Fonts#Roboto";
}
