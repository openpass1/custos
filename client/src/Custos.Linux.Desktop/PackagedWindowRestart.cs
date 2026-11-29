using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Custos.Core;
using Custos.Core.Updates;
using Custos.Desktop;

namespace Custos.Linux.Desktop;

/// <summary>Reopens the installed window in its own user session after a package upgrade.</summary>
internal static class PackagedWindowRestart
{
    public static void Watch(IClassicDesktopStyleApplicationLifetime desktop)
    {
        string? executable = Environment.ProcessPath;
        if (executable is not ("/usr/lib/custos-desktop/gui/custos-gui" or "/usr/libexec/custos-desktop/gui/custos-gui"))
        {
            return;
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            if (desktop.MainWindow is not MainWindow { IsVisible: true } window ||
                desktop.Windows.Any(other => other != window && other.IsVisible))
            {
                return;
            }

            var monitor = window.ViewModel.Monitor;
            // A newer agent alone is also possible with a standalone installation. Wait for the package to replace this executable.
            if (!monitor.IsConnected || monitor.Snapshot is not { ProgramUpdate.Installing: false } ||
                !ProgramReleases.IsNewer(monitor.Status.Hello?.ServiceVersion, CustosInfo.Version) ||
                !File.Exists(executable) || new FileInfo("/proc/self/exe").LinkTarget is not { } running || running == executable)
            {
                return;
            }

            timer.Stop();
            window.SaveLayout();
            if (TryStart(executable))
            {
                window.Close();
            }
            else
            {
                window.ViewModel.Snack(DesktopStrings.UpdateReopenFailed);
            }
        };
        desktop.Exit += (_, _) => timer.Stop();
        timer.Start();
    }

    private static bool TryStart(string executable)
    {
        try
        {
            using var next = Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(executable),
            });
            return next is not null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Trace.TraceWarning("Could not reopen the CUSTOS window: {0}", ex.Message);
            return false;
        }
    }
}
