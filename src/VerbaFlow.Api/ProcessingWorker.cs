using VerbaFlow.Core.Domain;
using VerbaFlow.Core.Audit;
using VerbaFlow.Infrastructure.Services;

namespace VerbaFlow.Api;

/// <summary>Background worker that runs queued recordings and imports through processing.</summary>
public sealed class ProcessingWorker(ProcessingQueue queue, ProcessingService processing, FailureReporter reporter, Stores stores,
    ILogger<ProcessingWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await ResumeUnfinishedAsync();
        await foreach (var id in queue.ReadAllAsync(ct))
        {
            try { await processing.ProcessAsync(id, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { await reporter.ReportAsync("worker", id, ex); }
        }
    }

    /// <summary>
    /// The queue lives in memory, so recordings that were waiting or being converted when VerbaFlow last stopped are
    /// started again from the beginning (the recording itself is kept, so nothing is lost).
    /// </summary>
    private async Task ResumeUnfinishedAsync()
    {
        try
        {
            var waiting = (await stores.Items.ListAsync())
                .Where(i => i.Processing == ProcessingState.Running && !i.IsLocked).ToList();
            foreach (var item in waiting)
            {
                await stores.Audit.AppendAsync(null, "system", "speak", item.Id, "processing.resumed",
                    AuditChain.Details(("reason", "VerbaFlow was stopped before it finished; started again")));
                queue.Enqueue(item.Id);
            }
            if (waiting.Count > 0) log.LogInformation("Processing: {Count} recordings left unfinished when VerbaFlow stopped are being converted again", waiting.Count);
        }
        catch (Exception ex) { await reporter.ReportAsync("worker", null, ex); }
    }
}
