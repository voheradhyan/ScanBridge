using ScanBridge.Common;
using ScanBridge.Protocol;

namespace PrintBridge.Server;

/// <summary>
/// One user's delivery queue: jobs go out one at a time, in order. Different users have different
/// queues (see <see cref="JobDispatcher"/>), so one user's stuck PC never holds up another user.
/// </summary>
public sealed class SessionQueue
{
    public const string NotConnectedText = "PrintBridge: your PC is not connected";

    public static readonly TimeSpan NotConnectedTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(2);

    private readonly ISessionDirectory _directory;
    private readonly IJobDelivery _delivery;
    private readonly ISpoolerJobControl _spooler;
    private readonly JobBuffer _buffer;
    private readonly IEventSink _events;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly CancellationToken _ct;
    private readonly IUserNotifier? _notifier;
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;

    /// <param name="delay">Waits between route checks. Injected so the 60 s rule is testable instantly.</param>
    public SessionQueue(
        ISessionDirectory directory,
        IJobDelivery delivery,
        ISpoolerJobControl spooler,
        JobBuffer buffer,
        IEventSink events,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken ct = default,
        IUserNotifier? notifier = null)
    {
        _notifier = notifier;
        _directory = directory;
        _delivery = delivery;
        _spooler = spooler;
        _buffer = buffer;
        _events = events;
        _delay = delay ?? Task.Delay;
        _ct = ct;
    }

    /// <summary>Queues a job behind this user's earlier ones. The task completes when the job has been delivered or failed.</summary>
    public Task EnqueueAsync(CapturedJob job)
    {
        lock (_gate)
        {
            _tail = RunAfterAsync(_tail, job);
            return _tail;
        }
    }

    private async Task RunAfterAsync(Task previous, CapturedJob job)
    {
        // Yield first so processing never runs inside the enqueue lock or on the caller's loop.
        await Task.Yield();
        await previous.ConfigureAwait(false); // never faults: ProcessAsync handles every exception
        await ProcessAsync(job).ConfigureAwait(false);
    }

    private async Task ProcessAsync(CapturedJob job)
    {
        try
        {
            (uint Session, PrintResultMessage Result)? delivered = await DeliverWithinBudgetAsync(job).ConfigureAwait(false);
            if (delivered is null)
            {
                Fail(job, NotConnectedText);
                return;
            }

            (uint session, PrintResultMessage result) = delivered.Value;
            if (result.Status is PrintStatus.Received or PrintStatus.Printed)
            {
                PrintLog.Logger.Information("Job {JobId} delivered to session {Session} ({Length} bytes)",
                    job.SpoolerJobId, session, job.Length);
                Settle(job, () => _spooler.Complete(job.SpoolerJobId));
            }
            else
            {
                Fail(job, result.Message);
            }
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            // Shutting down. Delete the file now rather than leave it for the next start's sweep.
            _buffer.Delete(job.BufferPath);
        }
        catch (Exception ex)
        {
            PrintLog.Logger.Error(ex, "Delivery of job {JobId} failed", job.SpoolerJobId);
            Fail(job, "PrintBridge: could not deliver the job to your PC");
        }
    }

    /// <summary>
    /// Waits for the owner's PC for up to <see cref="NotConnectedTimeout"/> in total. "Not connected" is
    /// two things and both retry inside the same budget: no usable session yet (the user has not
    /// reconnected), and a session whose agent is not ready or has no link to the PC (right after a
    /// reconnect the agent is being relaunched and its channel may still be backing off).
    /// </summary>
    /// <returns>The session and the PC's answer, or null once the budget is spent without reaching the PC.</returns>
    private async Task<(uint Session, PrintResultMessage Result)?> DeliverWithinBudgetAsync(CapturedJob job)
    {
        TimeSpan waited = TimeSpan.Zero;
        while (true)
        {
            uint? session = JobRouter.Route(job, _directory);
            if (session is not null)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                DeliveryOutcome outcome = await _delivery.DeliverAsync(job, session.Value, _ct).ConfigureAwait(false);
                if (!outcome.NotConnected) return (session.Value, outcome.Result!);

                // The attempt itself (a pipe connect waits a few seconds) counts against the budget too.
                waited += clock.Elapsed;
            }

            if (waited >= NotConnectedTimeout) return null;

            await _delay(RecheckInterval, _ct).ConfigureAwait(false);
            waited += RecheckInterval;
        }
    }

    private void Fail(CapturedJob job, string reason)
    {
        PrintLog.Logger.Warning("Job {JobId} failed: {Reason}", job.SpoolerJobId, reason);
        try { _events.JobFailed(job, reason); }
        catch (Exception ex) { PrintLog.Logger.Warning(ex, "Event sink threw for job {JobId}", job.SpoolerJobId); }
        NotifyOwner(job, reason);
        Settle(job, () => _spooler.Fail(job.SpoolerJobId, reason));
    }

    /// <summary>
    /// Tells the person who printed. With the Local Port route the spooler has usually retired the job by
    /// now, so its status text is not seen; this message in the owner's session is what they get.
    /// </summary>
    private void NotifyOwner(CapturedJob job, string reason)
    {
        if (_notifier is null) return;
        try
        {
            if (JobRouter.NoticeSession(job, _directory) is uint session)
                _notifier.Notify(session, FailureNotice.Title, FailureNotice.Message(job.DocumentName, reason));
        }
        catch (Exception ex) { PrintLog.Logger.Warning(ex, "Could not notify the owner of job {JobId}", job.SpoolerJobId); }
    }

    /// <summary>Tells the spooler, then always deletes the buffer, even if the spooler call throws.</summary>
    private void Settle(CapturedJob job, Action tellSpooler)
    {
        try { tellSpooler(); }
        catch (Exception ex) { PrintLog.Logger.Warning(ex, "Spooler call for job {JobId} failed", job.SpoolerJobId); }
        finally { _buffer.Delete(job.BufferPath); }
    }
}
