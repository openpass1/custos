using Custos.Core;
using Custos.Core.Ipc;
using Custos.Core.Monitor;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>Full replacements only. The service deliberately does not send its directory list to clients.</summary>
internal static class WorkspaceAccess
{
    internal static bool Supported(ServerLinkInfo server) => CustosEdition.IsLinux
        && server.WorkspaceChangeStamp is { Length: > 0 } && server.WorkspaceDatabaseSupported
        && server.WorkspaceApplicationSupported && server.WorkspaceCloudSupported && server.WorkspaceSftpSupported
        && server.WorkspaceMode is null or "off" or "suspended" or "folders" or "helper" or "database" or "helper+database";

    internal static bool Current(AgentSnapshot initial, AgentSnapshot? fresh) =>
        fresh is not null && Supported(initial.Server) && Supported(fresh.Server)
        && initial.ConfigRevision == fresh.ConfigRevision && initial.Settings.AllowRemoteEdit == fresh.Settings.AllowRemoteEdit
        && initial.Server.WorkspaceChangeStamp == fresh.Server.WorkspaceChangeStamp
        && MonitorClient.HaveSameServerUrl(initial.Server.ServerUrl, fresh.Server.ServerUrl)
        && initial.Server.AgentId == fresh.Server.AgentId && initial.Server.ServerFingerprint == fresh.Server.ServerFingerprint
        && initial.Server.AgentFingerprint == fresh.Server.AgentFingerprint;

    internal static bool Applied(ServerConnectRequest request, ServerLinkInfo server) =>
        Supported(server) && request.WorkspaceRoots is { } roots && request.ExpectedWorkspaceChangeStamp is not null
        && request.ExpectedWorkspaceChangeStamp != server.WorkspaceChangeStamp
        && MonitorClient.HaveSameServerUrl(request.ServerUrl, server.ServerUrl)
        && RegistrationCode.TryParse(request.Code, out _)?.Fingerprint is { } fingerprint
        && (server.ServerFingerprint is null || MonitorCrypto.NormalizeFingerprint(server.ServerFingerprint) == fingerprint)
        && server.WorkspaceMode == (roots.Count == 0 ? "off" : ServerLinkInfo.GrantedMode(request.WorkspaceHelper == true, request.WorkspaceDatabase == true))
        && server.WorkspaceApplicationGranted == (request.WorkspaceApplications is { Count: > 0 })
        && server.WorkspaceCloudGranted == (request.WorkspaceCloud == true)
        && server.WorkspaceSftpGranted == (request.WorkspaceSftpTasks is { Count: > 0 });

    internal static bool HasGrant(ServerLinkInfo server) => server.WorkspaceMode is not (null or "off");

    internal static string Summary(ServerLinkInfo server) => server.WorkspaceMode switch
    {
        null => DesktopStrings.WorkspaceNoAccess,
        "off" => DesktopStrings.WorkspaceOff,
        "suspended" => DesktopStrings.WorkspaceSuspended,
        _ => Strings.Format(DesktopStrings.WorkspaceCurrent, string.Join(", ",
            Permissions(server.WorkspaceMode is "helper" or "helper+database", server.WorkspaceMode is "database" or "helper+database",
                server.WorkspaceCloudGranted, server.WorkspaceApplicationGranted, server.WorkspaceSftpGranted))),
    };

    internal static IEnumerable<string> Permissions(bool helper, bool database, bool cloud, bool applications, bool sftp)
    {
        yield return DesktopStrings.WorkspaceFolders;
        if (helper)
        {
            yield return DesktopStrings.WorkspaceHelper;
        }
        if (database)
        {
            yield return DesktopStrings.WorkspaceDatabase;
        }
        if (cloud)
        {
            yield return DesktopStrings.WorkspaceCloud;
        }
        if (applications)
        {
            yield return DesktopStrings.WorkspaceApplications;
        }
        if (sftp)
        {
            yield return DesktopStrings.WorkspaceSftp;
        }
    }
}
