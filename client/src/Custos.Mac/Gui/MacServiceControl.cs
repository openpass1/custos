using System.Diagnostics;
using Custos.Core;
using Custos.Service.Ipc;
using Custos.Service.Platform;

namespace Custos.Mac.Gui;

internal enum ServiceOperation { Start, Stop, Restart }

internal static class MacServiceControl
{
    public static bool Available => App.IsInstalled && File.Exists(MacPaths.LaunchdPlist)
        && Native.Account(Native.geteuid()) is { } account && ClientIdentity.IsAdministrator(account);

    public static async Task RunAsync(ServiceOperation operation)
    {
        if (!Available)
        {
            return;
        }

        const string launchctl = "/bin/launchctl";
        string service = $"system/{CustosInfo.MacServiceLabel}";
        string stop = $"if {launchctl} print {service} >/dev/null 2>&1; then {launchctl} bootout {service} || exit $?; fi";
        string start = $"if ! {launchctl} print {service} >/dev/null 2>&1; then {launchctl} bootstrap system {MacPaths.LaunchdPlist} || exit $?; fi; {launchctl} kickstart {service}";
        string command = operation switch
        {
            ServiceOperation.Start => start,
            ServiceOperation.Stop => stop,
            ServiceOperation.Restart => $"{stop}; {start}",
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

        // These commands name the installed CUSTOS launch daemon only. macOS presents its own administrator prompt.
        var info = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, RedirectStandardError = true };
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add($"do shell script \"{command}\" with administrator privileges");
        using var process = Process.Start(info) ?? throw new IOException(MacStrings.ServiceCommandFailed);
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0 && !error.Contains("(-128)", StringComparison.Ordinal))
        {
            throw new IOException($"{MacStrings.ServiceCommandFailed}\n{error.Trim()}");
        }
    }
}
