using Custos.Core;
using Custos.Core.Databases;
using Custos.Core.Model;

namespace Custos.Service.Platform;

internal sealed partial class WorkspaceDatabaseCatalog
{
    internal IDbClient CreateBoundClient(TaskDatabaseServer server)
    {
        if (!WorkspaceDatabasePolicy.IsServer(server))
        {
            throw new DbException(Messages.DbOutputInvalid);
        }

        return new BoundClient(this, new TaskDatabaseServer
        {
            Id = server.Id, WorkspaceInstanceId = server.WorkspaceInstanceId, BinDir = server.BinDir, Host = server.Host,
            Port = server.Port, Engine = server.Engine, AllDatabases = false, Include = [.. server.Include],
        });
    }

    private sealed class BoundClient(WorkspaceDatabaseCatalog catalog, TaskDatabaseServer selection) : IDbClient
    {
        private Candidate? _checked;

        private Candidate Check(CancellationToken token)
        {
            try
            {
                var current = Guard(TimeSpan.FromSeconds(30), deadline => catalog.Selected(selection, deadline), "unavailable", token);
                if (_checked is not null)
                {
                    CheckIdentity(_checked, current, selection.Include);
                }
                return current;
            }
            catch (WorkspaceDatabaseException)
            {
                throw new DbException(Messages.DbOutputInvalid);
            }
        }

        public DbServerInfo Inspect(CancellationToken cancellationToken)
        {
            _checked = Check(cancellationToken);
            return new DbServerInfo(_checked.Instance.Version, [.. selection.Include], null) { CaseSensitiveNames = true };
        }

        public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken)
        {
            if (_checked is null || database is null || !selection.Include.Contains(database, StringComparer.Ordinal))
            {
                throw new DbException(Messages.DbOutputInvalid);
            }
            var current = Check(cancellationToken);
            try
            {
                var dump = current.Client!.StartDump(database, current.Instance.Version, cancellationToken);
                return new BoundDump(dump, () => Check(cancellationToken));
            }
            catch (DbException)
            {
                throw new DbException(Messages.DbOutputInvalid);
            }
        }
    }

    private sealed class BoundDump(IDbDump dump, Action recheck) : IDbDump
    {
        public Stream Output => dump.Output;
        public void Dispose() => dump.Dispose();

        public DbDumpExit WaitForExit()
        {
            var result = dump.WaitForExit();
            if (result.Code == 0)
            {
                try
                {
                    recheck();
                    return new DbDumpExit(0, "");
                }
                catch (DbException)
                {
                    return new DbDumpExit(1, "");
                }
            }
            return new DbDumpExit(result.Code, "");
        }
    }
}
