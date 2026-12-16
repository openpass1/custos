#if !CUSTOS_LEGACY
using Custos.Core.Ipc;
using Custos.Core.Remote;

namespace Custos.Core.Agent;

public sealed partial class HelperCoordinator
{
    // Deliberately separate from Verify, Preview and Save. Inspection cannot issue a grant,
    // refresh the approved policy or inject values into a task, even with a dishonest SSH peer.
    private HelperResult InspectApplications(HelperRegistry.Connection connection, CancellationToken token)
    {
        if (connection.Source is not { } source || !SshKeys.IsFingerprint(connection.Pin)
            || source.Root != connection.Root || (source.Scope is null
                ? connection.Scope is not null : !source.Scope.SameAs(connection.Scope)))
        {
            return Error(Messages.SnapshotRequired);
        }
        var scope = connection.Scope;
        HelperApplication[] rows;
        if (scope is not null && Enumerable.Range(0, scope.Roots.Length).All(i => SnapshotApplications.Excluded(scope, i)))
        {
            // Nothing is eligible. No SSH command (including a metadata check) is needed.
            rows = [.. scope.Roots.Select(_ => new HelperApplication("excluded"))];
        }
        else
        {
            byte[] pin = SnapshotWire.BoundHash(connection.Id, Convert.FromHexString(source.PolicySha256));
            try
            {
                byte[] data = ReadMetadata(connection, SnapshotApplications.Command, SnapshotApplications.Size(scope), token);
                rows = SnapshotApplications.Decode(data, pin, scope);
            }
            catch (SnapshotFailure error) when (error.Status == SnapshotStatus.Refused)
            {
                return Error(Messages.SnapshotInspectionRefused);
            }
            catch (SnapshotFailure error) when (error.Status == SnapshotStatus.DatabaseFailed)
            {
                return Error(Messages.SnapshotInspectionDatabase);
            }
        }
        return new HelperResult { Ok = true, Connection = connection.Describe(), Applications = rows };
    }
}
#endif
