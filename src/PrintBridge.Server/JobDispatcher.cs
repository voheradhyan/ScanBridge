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

    public JobDispatcher(Func<SessionQueue> newQueue) => _newQueue = newQueue;

    public Task DispatchAsync(CapturedJob job) =>
        _queues.GetOrAdd(job.Owner, _ => _newQueue()).EnqueueAsync(job);

    public async Task RunAsync(ISpoolSource source, CancellationToken ct)
    {
        await foreach (CapturedJob job in source.JobsAsync(ct).ConfigureAwait(false))
        {
            Log.Logger.Information("Captured job {JobId} ({Length} bytes)", job.SpoolerJobId, job.Length);
            _ = DispatchAsync(job); // deliberately not awaited: the queue owns the job from here
        }
    }
}
