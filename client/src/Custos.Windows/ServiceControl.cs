using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Custos.Core;
using Custos.Desktop;
using Custos.Gui;

namespace Custos.Windows;

/// <summary>
/// Runs service start, stop and restart from the tray. A helper copy handles each operation with one UAC prompt,
/// waits for the service to reach its requested state and reports Windows errors to the user.
/// </summary>
internal static partial class ServiceControl
{
    public const string StartArgument = "--service-start";
    public const string StopArgument = "--service-stop";
    public const string RestartArgument = "--service-restart";

    /// <summary>The user said "No" to the UAC prompt.</summary>
    private const int ErrorCancelled = 1223;

    private const uint MessageBoxError = 0x10;

    /// <summary>A run being stopped finishes its current file first; a big one on a slow share takes a while.</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromMinutes(2);

    /// <summary>The state of the service as Windows sees it, or null when it is not installed or cannot be asked.</summary>
    public static ServiceControllerStatus? Query()
    {
        try
        {
            using var service = new ServiceController(CustosInfo.ServiceName);
            return service.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Runs the elevated helper and returns whether it completed the requested operation.</summary>
    public static async Task<bool> RequestElevatedAsync(SystemServiceAction action)
    {
        if (Environment.ProcessPath is not { } path)
        {
            return false;
        }

        var info = new ProcessStartInfo(path, action switch
        {
            SystemServiceAction.Start => StartArgument,
            SystemServiceAction.Stop => StopArgument,
            SystemServiceAction.Restart => RestartArgument,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        })
        {
            UseShellExecute = true,
            Verb = "runas",
        };
        try
        {
            using var process = Process.Start(info);
            if (process is null)
            {
                return false;
            }

            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return false;
        }
    }

    /// <summary>The copy with administrator rights: starts or stops the service and waits for it. Returns the exit code.</summary>
    public static int Run(string command)
    {
        try
        {
            using var service = new ServiceController(CustosInfo.ServiceName);
            if (command is StopArgument or RestartArgument)
            {
                if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
                {
                    service.Stop();
                }

                service.WaitForStatus(ServiceControllerStatus.Stopped, WaitLimit);
            }

            if (command is StartArgument or RestartArgument)
            {
                service.Refresh();
                if (service.Status is not (ServiceControllerStatus.Running or ServiceControllerStatus.StartPending))
                {
                    service.Start();
                }

                service.WaitForStatus(ServiceControllerStatus.Running, WaitLimit);
            }

            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or System.ServiceProcess.TimeoutException)
        {
            // InvalidOperationException wraps the Windows error ("The service did not respond…") in InnerException.
            string reason = ex.InnerException?.Message ?? ex.Message;
            _ = MessageBox(IntPtr.Zero, Strings.Format(command == StartArgument ? Strings.ServiceStartFailed
                : command == StopArgument ? Strings.ServiceStopFailed : DesktopStrings.SystemServiceFailed, reason), Strings.AppTitle, MessageBoxError);
            return 1;
        }
    }

    // This copy has no window of its own: the message box of Windows is enough for one line of error.
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int MessageBox(IntPtr owner, string text, string caption, uint type);
}
