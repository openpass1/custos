#if !CUSTOS_LEGACY
using System.Globalization;
using System.Text;
using Custos.Core.Model;

namespace Custos.Core.Databases;

/// <summary>One Oracle 12c+ Data Pump logical export per schema, not a physical RMAN backup.</summary>
internal sealed class OracleClient(TaskDatabaseServer server, DbAccount? account) : IDbClient
{
    private const string Tool = "sqlplus";
    private const string Eligible = """
        oracle_maintained = 'N' AND
        (username = USER OR EXISTS (SELECT 1 FROM session_roles WHERE role = 'DATAPUMP_EXP_FULL_DATABASE'))
        """;

    public DbServerInfo Inspect(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string query = $"""
            {CheckDirectory()}
            SET SERVEROUTPUT ON SIZE UNLIMITED
            DECLARE
              db_version VARCHAR2(200);
              compatibility VARCHAR2(200);
            BEGIN
              DBMS_UTILITY.DB_VERSION(db_version, compatibility);
              DBMS_OUTPUT.PUT_LINE('V:' || db_version);
              FOR u IN (SELECT username FROM all_users WHERE {Eligible} ORDER BY username) LOOP
                DBMS_OUTPUT.PUT_LINE('D:' || RAWTOHEX(UTL_I18N.STRING_TO_RAW(u.username, 'AL32UTF8')));
              END LOOP;
            END;
            /
            """;
        return ServerExport.ReadInventory(Run(query, query: true, cancellationToken), Tool, new UTF8Encoding(false, true));
    }

    public IDbDump StartDump(string? database, string version, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsIdentifier(database))
        {
            throw new DbException(Messages.DbNativeBadName);
        }

        return NativeDb.Stage(ServerExport.StagingFolder(server), ".dmp", path =>
        {
            // A Data Pump job can outlive a disconnected SQL*Plus session. Use an unguessable
            // per-run identifier (within 12.1's 30-byte limit) for cancellation by the same owner.
            string job = "CUSTOS_" + Guid.NewGuid().ToString("N")[..23].ToUpperInvariant();
            string script = ExportScript(database!, Path.GetFileName(path), job);
            try
            {
                string[] lines = ServerExport.Confirm(Run(script, query: false, cancellationToken), Tool);
                if (lines.Length != 0)
                {
                    throw new DbException(Messages.Format(Messages.DbNativeBadResponse, Tool));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or DbException)
            {
                StopJob(job, ex);
                throw;
            }
        }, cancellationToken);
    }

    private string DirectoryObject => IsIdentifier(server.DirectoryObject)
        ? server.DirectoryObject!.ToUpperInvariant()
        : throw new DbException(Messages.DbOracleService);

    private static bool IsIdentifier(string? value) => value is { Length: > 0 and <= 128 }
        && char.IsAsciiLetter(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '#');

    private string Run(string script, bool query, CancellationToken token)
    {
        var (host, port) = ServerExport.Endpoint(server);
        if (!IsIdentifier(account?.User) || string.IsNullOrEmpty(account!.Password)
            || account.Password.Any(c => char.IsControl(c) || c == '"') || account.Password.Length > 128)
        {
            throw new DbException(Messages.DbOracleAccount);
        }

        if (server.ServiceName is not { Length: > 0 and <= 255 } service
            || !service.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' or '$' or '#'))
        {
            throw new DbException(Messages.DbOracleService);
        }

        // Restrict SQL*Plus scripts and disable substitution before the password appears.
        // CONNECT travels only through stdin. Both streams are untrusted and may contain secrets.
        string input = $"""
            WHENEVER OSERROR EXIT FAILURE ROLLBACK
            WHENEVER SQLERROR EXIT FAILURE ROLLBACK
            SET ECHO OFF
            SET DEFINE OFF
            CONNECT {account.User}/"{account.Password}"@//{host}:{port.ToString(CultureInfo.InvariantCulture)}/{service}
            SET DEFINE OFF
            SET PAGESIZE 0
            SET RECSEP OFF
            SET VERIFY OFF
            SET HEADING OFF
            SET FEEDBACK OFF
            SET LINESIZE 32767
            SET SERVEROUTPUT OFF
            {script}
            SELECT 'CUSTOS_DONE' FROM dual;
            EXIT SUCCESS
            """;
        return NativeDb.Run(server, Tool, ["-S", "-L", "-R", "3", "/nolog"], token, input + "\n",
            new Dictionary<string, string> { ["NLS_LANG"] = "AMERICAN_AMERICA.AL32UTF8" }, query);
    }

    // Only a DIRECTORY object resolving to the agent's staging folder is acceptable. Check
    // again immediately before opening the job; never let a path become SQL*Plus script text.
    private string CheckDirectory()
    {
        string path = ServerExport.StagingFolder(server);
        if (Encoding.UTF8.GetByteCount(path) > 1000)
        {
            throw new DbException(Messages.DbOracleDirectory);
        }

        string hex = Convert.ToHexString(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(path)));
        return $"""
            DECLARE
              actual VARCHAR2(4000);
              expected VARCHAR2(4000) := UTL_I18N.RAW_TO_CHAR(HEXTORAW('{hex}'), 'AL32UTF8');
            BEGIN
              SELECT directory_path INTO actual FROM all_directories WHERE directory_name = '{DirectoryObject}';
              IF actual IS NULL OR actual NOT IN (expected, expected || '/', expected || CHR(92)) THEN
                RAISE_APPLICATION_ERROR(-20001, 'Unexpected Data Pump directory');
              END IF;
            END;
            /
            """;
    }

    private string ExportScript(string schema, string file, string job)
    {
        if (!file.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-'))
        {
            throw new DbException(Messages.DbOracleDirectory);
        }

        return $"""
            {CheckDirectory()}
            DECLARE
              h NUMBER;
              eligible_count NUMBER;
              state VARCHAR2(128);
              status SYS.KU$_STATUS;
              header SYS.KU$_DUMPFILE_INFO;
              file_type NUMBER;
            BEGIN
              SELECT COUNT(*) INTO eligible_count FROM all_users WHERE username = '{schema}' AND {Eligible};
              IF eligible_count <> 1 THEN
                RAISE_APPLICATION_ERROR(-20002, 'Unavailable schema');
              END IF;
              h := DBMS_DATAPUMP.OPEN('EXPORT', 'SCHEMA', job_name => '{job}');
              DBMS_DATAPUMP.ADD_FILE(h, '{file}', '{DirectoryObject}', reusefile => 0);
              DBMS_DATAPUMP.METADATA_FILTER(h, 'SCHEMA_EXPR', 'IN (''{schema}'')');
              DBMS_DATAPUMP.SET_PARAMETER(h, 'FLASHBACK_TIME', 'SYSTIMESTAMP');
              DBMS_DATAPUMP.START_JOB(h);
              LOOP
                DBMS_DATAPUMP.GET_STATUS(h, DBMS_DATAPUMP.KU$_STATUS_JOB_ERROR +
                  DBMS_DATAPUMP.KU$_STATUS_JOB_STATUS + DBMS_DATAPUMP.KU$_STATUS_WIP, -1, state, status);
                IF BITAND(status.mask, DBMS_DATAPUMP.KU$_STATUS_JOB_ERROR) <> 0 OR
                   (BITAND(status.mask, DBMS_DATAPUMP.KU$_STATUS_JOB_STATUS) <> 0 AND status.job_status.error_count > 0) THEN
                  RAISE_APPLICATION_ERROR(-20003, 'Data Pump reported errors');
                END IF;
                EXIT WHEN state IN ('COMPLETED', 'STOPPED');
              END LOOP;
              DBMS_DATAPUMP.DETACH(h);
              IF state <> 'COMPLETED' THEN
                RAISE_APPLICATION_ERROR(-20004, 'Data Pump stopped');
              END IF;
              DBMS_DATAPUMP.GET_DUMPFILE_INFO('{file}', '{DirectoryObject}', header, file_type);
              IF NVL(file_type, 0) <> 1 THEN
                RAISE_APPLICATION_ERROR(-20005, 'Invalid Data Pump header');
              END IF;
            END;
            /
            """;
    }

    private void StopJob(string job, Exception original)
    {
        string script = $"""
            DECLARE
              h NUMBER;
            BEGIN
              FOR j IN (SELECT job_name FROM user_datapump_jobs WHERE job_name = '{job}') LOOP
                h := DBMS_DATAPUMP.ATTACH(j.job_name);
                DBMS_DATAPUMP.STOP_JOB(h, immediate => 1, keep_master => 0);
              END LOOP;
            END;
            /
            """;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            ServerExport.Confirm(Run(script, query: true, limit.Token), Tool);
        }
        catch (Exception ex) when (ex is DbException or OperationCanceledException)
        {
            string message = Messages.Format(Messages.DbOracleStop, job);
            if (original is OperationCanceledException stopped)
            {
                throw new OperationCanceledException(message, original, stopped.CancellationToken);
            }

            throw new DbException(message, original);
        }
    }
}
#endif
