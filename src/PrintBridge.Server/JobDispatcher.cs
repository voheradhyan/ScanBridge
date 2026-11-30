using System.Collections.Concurrent;
using System.Security.Principal;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>
/// Reads captured jobs as fast as the spooler produces them and hands each to its owner's
/// <see cref="SessionQueue"/>. Taking jobs off the port never waits on delivery, which is what
/// keeps one user's offline PC from holding up the spooler for everyone.
/// </summary>
public sealed class JobDispatcher
{
    private readonly ConcurrentDictionary<SecurityIdentifier, SessionQueue> _queues = new();
    private readonly Func<SessionQueue> _newQueue;

    private readonly JobBuffer? _buffer;

    /// <param name="buffer">Used to delete a job's file if it cannot even be queued.</param>
    public JobDispatcher(Func<SessionQueue> newQueue, JobBuffer? buffer = null)
    {
        _newQueue = newQueue;
        _buffer = buffer;
    }

    public Task DispatchAsync(CapturedJob job) =>
        _queues.GetOrAdd(job.Owner, _ => _newQueue()).EnqueueAsync(job);

    /// <summary>Dispatches and observes the outcome: nothing is left as an unobserved faulted task.</summary>
    private async Task ObserveAsync(CapturedJob job)
    {
        try
        {
            await DispatchAsync(job).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            PrintLog.Logger.Error(ex, "Job {JobId} could not be queued", job.SpoolerJobId);
            _buffer?.Delete(job.SpoolerJobId);
        }
    }

    public async Task RunAsync(ISpoolSource source, CancellationToken ct)
    {
        await foreach (CapturedJob job in source.JobsAsync(ct).ConfigureAwait(false))
        {
            PrintLog.Logger.Information("Captured job {JobId} ({Length} bytes)", job.SpoolerJobId, job.Length);
            _ = ObserveAsync(job); // deliberately not awaited: the queue owns the job from here
        }
    }
}
