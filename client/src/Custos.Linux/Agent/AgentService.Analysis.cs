using Custos.Core.Ipc;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private int _analysisRunning;

    internal async Task<AnalysisReport> AnalyzeAsync(AnalysisRequest request, CancellationToken closing)
    {
        static AgentRequestException Changed() => new(PipeProtocol.Errors.Conflict, LinuxStrings.CliTestTaskChanged);

        if (!request.IsValid())
        {
            throw new AgentRequestException(PipeProtocol.Errors.Invalid, LinuxStrings.AnalyzeUsage);
        }

        if (Interlocked.CompareExchange(ref _analysisRunning, 1, 0) != 0)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Conflict, LinuxStrings.AnalyzeBusy);
        }

        // If a kernel call stalls, stop waiting, but hold the single slot until the worker really exits.
        var limit = CancellationTokenSource.CreateLinkedTokenSource(closing, _stopping);
        limit.CancelAfter(TimeSpan.FromSeconds(request.CheckDatabases ? 50 : 20));
        var token = limit.Token;
        var worker = Task.Run(() =>
        {
            try
            {
                var task = request.TaskId is { } id ? _config.GetTask(id) ?? throw NotFound() : null;
                if (task is not null && task.Revision != request.Revision)
                {
                    throw Changed();
                }
                if (task is not null && task.DbServers.Count > DatabaseAssessment.MaxSources)
                {
                    throw new AgentRequestException(PipeProtocol.Errors.Invalid,
                        LinuxStrings.Format(LinuxStrings.AnalyzeTooMany, DatabaseAssessment.MaxSources));
                }
                var apps = request.HasApplications ? ApplicationInventory.Read(request, task, token) : null;
                string[] paths = request.SqliteFile is { } file ? [.. request.Paths, file] : request.Paths;
                var report = LinuxInventory.Collect(apps?.WithPaths(paths) ?? paths, token,
                    overviewIfEmpty: request.Discover is null);
                if (task is null)
                {
                    if (apps is not null)
                    {
                        return apps.Attach(report);
                    }
                    return request.SqliteFile is { } sqlite ? DatabaseAssessment.FileSource(report, sqlite, token) : report;
                }

                // Pin the saved revision across the inventory and the optional probes.
                if (_config.GetTask(task.Id)?.Revision != task.Revision)
                {
                    throw Changed();
                }
                var checkedReport = DatabaseAssessment.TaskSources(report, task, Platform, _config.GetCredential, request.CheckDatabases, token, apps);
                if (_config.GetTask(task.Id)?.Revision != task.Revision)
                {
                    throw Changed();
                }
                return apps?.Attach(checkedReport) ?? checkedReport;
            }
            finally
            {
                limit.Dispose();
                Volatile.Write(ref _analysisRunning, 0);
            }
        }, CancellationToken.None);
        try
        {
            return await worker.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!closing.IsCancellationRequested)
        {
            throw new AgentRequestException(PipeProtocol.Errors.Internal, LinuxStrings.AnalyzeTimeout);
        }
    }
}
