using Custos.Core.Ipc;
using Custos.Core.Monitor;

namespace Custos.Gui;

/// <summary>The status shown in the main window, based on the backup service's Monitor connection.</summary>
internal sealed record MonitorStatus(string Text, string Icon, bool Online = false, bool Warning = false)
{
    public bool IndicatorVisible => Online || Warning;

    public static MonitorStatus From(ServerLinkInfo? server)
    {
        string host = server?.ServerHost ?? string.Empty;
        return server?.State switch
        {
            null or ServerLinkStates.Off => new(Strings.ServerNotConnected, "cloud_off"),
            ServerLinkStates.Approved => new(Strings.Format(Strings.ServerOnline, host), "cloud_done", Online: true),
            ServerLinkStates.Pending => new(Strings.Format(Strings.ServerPending, host), "cloud_sync"),
            ServerLinkStates.Connecting => new(Strings.Format(Strings.ServerConnecting, host), "cloud_sync"),
            ServerLinkStates.Disabled => new(Strings.Format(Strings.ServerDisabled, host), "cloud_off", Warning: true),
            ServerLinkStates.Offline => new(Strings.Format(Strings.ServerOffline,
                server.OfflineSince is { } since ? Math.Max(0, (int)(DateTimeOffset.UtcNow - since).TotalMinutes) : 0), "cloud_off", Warning: true),
            _ => new(Strings.Format(Strings.ServerProblem, host, ServerLink.StateText(server.State).TrimEnd('.')), "cloud_off", Warning: true),
        };
    }
}
