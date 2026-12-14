using Custos.Core.Ipc;
using Custos.Linux.Analysis;
using Custos.Service.Platform;

namespace Custos.Service.Agent;

internal sealed partial class AgentService
{
    private int _analysisRunning;

    internal async Task<AnalysisReport> AnalyzeAsync(AnalysisRequest request, CancellationToken closing)
    {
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
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        var worker = Task.Run(() =>
        {
            try
            {
                return LinuxInventory.Collect(request.Paths, token);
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
