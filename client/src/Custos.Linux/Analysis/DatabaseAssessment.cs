using Custos.Core.Agent;
using Custos.Core.Backup;
using Custos.Core.Databases;
using Custos.Core.Model;
using Custos.Service.Platform;

namespace Custos.Linux.Analysis;

/// <summary>Separate what the agent sees, what the task specifies and what an explicit connection actually verified.</summary>
internal static class DatabaseAssessment
{
    internal const int MaxSources = 64;

    internal static DatabaseInventory Describe(DatabaseInventory inventory, CancellationToken token)
    {
        // Several instances may share the same tools. Only inspect the agent's own filesystem.
        var table = inventory.Candidates.Length == 0 ? null : LinuxInventory.ReadMountTable(token);
        var byEngine = new Dictionary<string, DatabaseReadiness>(StringComparer.Ordinal);
        return inventory with { Candidates = [.. inventory.Candidates.Select(DescribeCandidate)] };

        DatabaseCandidate DescribeCandidate(DatabaseCandidate candidate)
        {
            token.ThrowIfCancellationRequested();
            if (!byEngine.TryGetValue(candidate.Engine, out var readiness))
            {
                readiness = new(DatabaseToolCheck.Inspect(candidate.Engine, null, table, token))
                {
                    Staging = NeedsStage(candidate.Engine) ? "not_checked" : "not_required",
                };
                byEngine.Add(candidate.Engine, readiness);
            }
            return candidate with { Readiness = readiness };
        }
    }

    private static bool NeedsStage(string engine) => engine is DbEngines.SqlServer or DbEngines.Oracle;

    internal static AnalysisReport FileSource(AnalysisReport report, string path, CancellationToken token)
    {
        var source = new TaskDatabaseServer { Engine = DbEngines.Sqlite, DatabasePath = path };
        var facts = Metadata(source, null, LinuxInventory.ReadMountTable(token), token);
        return report with { Databases = report.Databases with { Sources = [new(1, source.Engine, facts)] } };
    }

    internal static AnalysisReport TaskSources(AnalysisReport report, TaskDefinition task, IBackupPlatform platform,
        Func<string, Credential?> credential, bool checkDatabases, CancellationToken token, ApplicationInventory? applications = null)
    {
        var sources = new List<DatabaseSource>();
        var variables = PathVariables.For(platform, task, report.ObservedAt.LocalDateTime);
        var table = LinuxInventory.ReadMountTable(token);
        bool attempted = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(28));
        // Work only on a copy. No task events, snapshots, destination checks, temp files or exports.
        foreach (var server in task.Clone().DbServers)
        {
            token.ThrowIfCancellationRequested();
            server.BinDir = variables.Expand(server.BinDir, out string? problem);
            var account = server.CredentialId is { } id ? credential(id) : null;
            var facts = problem is null ? Metadata(server, account, table, token)
                : new DatabaseReadiness(new("unknown", DbTools.NeededTools(server.Engine), null)) { Configuration = "invalid" };
            if (checkDatabases)
            {
                if (facts.Configuration is not ("valid" or "file_found") || facts.Tools.State is not ("found" or "embedded")
                    || facts.Staging is not ("agent_only" or "not_required"))
                {
                    facts = facts with { Connection = "blocked" };
                }
                else if (budget.IsCancellationRequested)
                {
                    facts = facts with { Connection = "budget_exhausted" };
                }
                else
                {
                    facts = Probe(facts, server, platform, ref attempted, applications, sources.Count + 1, budget.Token);
                }
            }

            sources.Add(new(sources.Count + 1, server.Engine, facts));
        }
        token.ThrowIfCancellationRequested();
        return report with
        {
            Mode = checkDatabases ? "database_check" : "metadata",
            DatabaseConnectionAttempted = attempted,
            Databases = report.Databases with { TaskRevision = task.Revision, Sources = [.. sources] },
        };
    }

    internal static DatabaseReadiness Metadata(TaskDatabaseServer server, Credential? account, MountTable? table, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tools = DatabaseToolCheck.Inspect(server.Engine, server.BinDir, table, token);
        string configuration = "valid";
        if (DbProviderSettings.Problem(server) is not null || !server.AllDatabases && server.Include.Count == 0)
        {
            configuration = "invalid";
        }
        else if (server.CredentialId is not null
            ? account is not { Kind: CredentialKinds.Db } || (DbEngines.IsBinary(server.Engine) && !account.HasSecret)
            : server.Engine is DbEngines.Oracle or DbEngines.Firebird)
        {
            configuration = "missing_credentials";
        }
        else if (server.Engine == DbEngines.Sqlite)
        {
            configuration = LocalPath(server.DatabasePath, table, file: true, token).State;
        }

        var facts = new DatabaseReadiness(tools) { Configuration = configuration };
        if (!NeedsStage(server.Engine))
        {
            return facts;
        }

        var stage = LocalPath(server.BackupDirectory, table, file: false, token);
        return facts with { Staging = stage.State, FreeBytes = stage.FreeBytes };
    }

    private static (string State, long? FreeBytes) LocalPath(string? path, MountTable? table, bool file, CancellationToken token)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4096 || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path))
        {
            return ("invalid", null);
        }
        if (table is null)
        {
            return ("unknown", null);
        }

        var fact = LinuxInventory.Resolve(path, table, token);
        if (fact.Resolved is not { } target)
        {
            return (fact.State, null);
        }
        if (Native.InspectMode(target, out _) is not { } mode)
        {
            return ("unknown", null);
        }
        if (file)
        {
            return ((mode & 0xf000) == 0x8000 ? "file_found" : "invalid", null);
        }
        if ((mode & 0xf000) != 0x4000)
        {
            return ("invalid", null);
        }
        try
        {
            // No write probe. The server may not share the path or have write access. Size of a future export is unknown.
            long free = new DriveInfo(target).AvailableFreeSpace;
            return (free == 0 ? "no_space" : "agent_only", free);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ("unknown", null);
        }
    }

    private static DatabaseReadiness Probe(DatabaseReadiness facts, TaskDatabaseServer server, IBackupPlatform platform,
        ref bool attempted, ApplicationInventory? applications, int number, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            limit.Token.ThrowIfCancellationRequested();
            var account = server.CredentialId is { } id ? platform.GetDbAccount(id) : null;
            var client = platform.CreateDbClient(server, account);
            attempted = true;
            var info = client.Inspect(limit.Token);
            limit.Token.ThrowIfCancellationRequested();
            applications?.Observe(number, server, info);
            return Selection(facts, server, info);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            return facts with { Connection = "timeout" };
        }
        catch (Exception ex) when (ex is DbException or BackupException or ConfigException or IOException or UnauthorizedAccessException)
        {
            // Do not include an exception, diagnostic stream, login, raw catalog or data directory in this report.
            return facts with { Connection = limit.IsCancellationRequested ? "timeout" : "failed" };
        }
    }

    internal static DatabaseReadiness Selection(DatabaseReadiness facts, TaskDatabaseServer server, DbServerInfo info)
    {
        var comparer = DbTools.NameComparer(server.Engine, info.CaseSensitiveNames);
        var visible = info.Databases.ToHashSet(comparer);
        // Match BackupEngine.SelectDatabases. An explicit SQL dump may include a system database.
        if (server.AllDatabases || DbEngines.IsBinary(server.Engine))
        {
            visible.ExceptWith(DbTools.SystemDatabases(server.Engine));
        }
        if (server.AllDatabases)
        {
            visible.ExceptWith(server.Exclude);
        }
        else
        {
            visible.IntersectWith(server.Include);
        }
        bool missing = !server.AllDatabases && !visible.SetEquals(server.Include);
        string version = new([.. info.Version.Take(40).TakeWhile(c => char.IsAsciiDigit(c) || c == '.')]);
        return facts with
        {
            Connection = "verified",
            ServerVersion = version.Length > 0 ? version : null,
            Selection = missing ? "missing" : visible.Count == 0 ? "empty" : "visible",
            SelectedCount = visible.Count,
        };
    }
}
