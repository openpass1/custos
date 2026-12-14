using Custos.Core.Backup;
using Custos.Core.Model;

namespace Custos.Core.Databases;

public static class DbProviderSettings
{
    /// <summary>Check provider-specific fields in both the editor probe and the actual job.</summary>
    public static string? Problem(TaskDatabaseServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!DbEngines.IsKnown(server.Engine))
        {
            return Messages.Format(Messages.DbEngineUnknown, server.Engine);
        }
        if (DbEngines.IsSingleDatabase(server.Engine) && (!server.AllDatabases || server.Include.Count != 0 || server.Exclude.Count != 0))
        {
            return Messages.DbSingleSource;
        }
        if (server.Engine == DbEngines.Sqlite)
        {
            return string.IsNullOrWhiteSpace(server.DatabasePath) || !Path.IsPathFullyQualified(server.DatabasePath)
                || BackupEngine.IsNetworkPath(server.DatabasePath) || PathVariables.HasVariables(server.DatabasePath)
                || server.DatabasePath.Any(char.IsControl) ? Messages.DbSqliteSource : null;
        }
#if !CUSTOS_LEGACY
        if (DbEngines.IsBinary(server.Engine))
        {
            try
            {
                NativeDb.Host(server);
            }
            catch (DbException ex)
            {
                return ex.Message;
            }
        }
#endif
        if (server.Engine == DbEngines.Firebird && string.IsNullOrWhiteSpace(server.DatabasePath))
        {
            return Messages.DbFirebirdSource;
        }
        if (server.Engine is DbEngines.SqlServer or DbEngines.Oracle)
        {
            if (string.IsNullOrWhiteSpace(server.BackupDirectory) || !Path.IsPathFullyQualified(server.BackupDirectory)
                || BackupEngine.IsNetworkPath(server.BackupDirectory) || PathVariables.HasVariables(server.BackupDirectory)
                || server.BackupDirectory.Any(char.IsControl))
            {
                return Messages.DbStageDirectory;
            }
            if (server.Engine == DbEngines.Oracle &&
                (string.IsNullOrWhiteSpace(server.ServiceName) || string.IsNullOrWhiteSpace(server.DirectoryObject)))
            {
                return Messages.DbOracleService;
            }
        }

        return null;
    }
}
