using System.Globalization;
using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Core.Remote;

namespace Custos.Service.Platform;

internal static partial class WorkspaceFiles
{
    internal static bool SftpScopeValid(WorkspaceGrant grant) =>
        grant is { Revoked: false, Roots.Count: > 0 and <= 8, Sftp.Targets: { Count: > 0 and <= 64 } targets }
        && targets.TrueForAll(t => t is { Digest.Length: 64 } && t.Digest.All(char.IsAsciiHexDigitLower)
            && TemplateId(t.TaskId) && TemplateId(t.DestinationId) && (t.Pin is null || SshKeys.IsFingerprint(t.Pin)))
        && targets.DistinctBy(t => (t.TaskId, t.DestinationId)).Count() == targets.Count
        && targets.Select(t => t.TaskId).Distinct(StringComparer.Ordinal).Count() <= 8;

    // Resolve names once in the local CLI. Further checks accept canonical UUIDs only.
    internal static WorkspaceGrant? GrantSftp(WorkspaceGrant grant, List<string> selectors, ConfigStore config)
    {
        if (selectors.Count == 0)
        {
            return grant with { Sftp = null };
        }
        if (selectors.Count > 8)
        {
            return null;
        }
        long revision = config.ConfigRevision;
        var index = config.GetTasks();
        var targets = new List<WorkspaceSftpTarget>();
        foreach (string selector in selectors)
        {
            if (ApplicationSelector(selector) is not { } id
                || index.Where(t => TemplateId(id) ? t.Id == id : t.Name == id).Take(2).ToArray() is not [var task]
                || targets.Exists(t => t.TaskId == task.Id)
                || !task.Destinations.Exists(d => d.Kind == DestinationKinds.Sftp))
            {
                return null;
            }
            foreach (var destination in task.Destinations.Where(d => d.Kind == DestinationKinds.Sftp))
            {
                if (targets.Count >= 64 || SftpTarget(config, task, destination) is not { } target)
                {
                    return null;
                }
                targets.Add(target);
            }
        }
        var candidate = grant with { Sftp = new WorkspaceSftpGrant([.. targets.OrderBy(t => t.TaskId, StringComparer.Ordinal)
            .ThenBy(t => t.DestinationId, StringComparer.Ordinal)]) };
        return config.ConfigRevision == revision && SftpScopeValid(candidate) ? candidate : null;
    }

    internal static WorkspaceSftpTarget? SftpTarget(ConfigStore config, TaskDefinition task, TaskDestination destination)
    {
        if (destination.Kind != DestinationKinds.Sftp || destination.Host is not { Length: > 0 and <= 253 } host
            || Uri.CheckHostName(host) == UriHostNameType.Unknown || destination.Port is < 1 or > 65535
            || destination.Path is not { Length: <= 1024 } path || path != path.Trim() || path.Any(char.IsControl)
            || PathVariables.HasVariables(path) || path.Split('/', '\\').Any(part => part is "." or "..")
            || destination.CredentialId is not { } id || !TemplateId(id) || config.SftpAccountStamp(task, id) is not { } stamp)
        {
            return null;
        }
        string digest = Hash(string.Join('\0', host, (destination.Port ?? 22).ToString(CultureInfo.InvariantCulture),
            path, id, stamp));
        return new WorkspaceSftpTarget(task.Id, destination.Id, digest, destination.ServerFingerprint);
    }
}
