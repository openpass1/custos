using System.Runtime.Versioning;

namespace Custos.Updates;

/// <summary>The updater runs in the service session and cannot enumerate windows on another user's desktop.
/// The running interface signals when its main or status window is visible. Windows releases the handle on exit.</summary>
[SupportedOSPlatform("windows")]
internal static class UpdateWindowSignal
{
    private static string Name(int processId) => $@"Global\CUSTOS.Gui.Visible.{processId}";

    public static EventWaitHandle? Create()
    {
        try
        {
            return new EventWaitHandle(false, EventResetMode.ManualReset, Name(Environment.ProcessId));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return null;
        }
    }

    public static bool IsVisible(int processId)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(Name(processId), out var signal))
            {
                using (signal)
                {
                    return signal.WaitOne(0);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            // Older clients and sessions that cannot share the hint continue to start in the tray.
        }

        return false;
    }
}
