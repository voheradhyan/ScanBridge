using PrintBridge.Server;
using ScanBridge.Protocol;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridgeServer;

[Trait("Platform", "Windows")]
public sealed class SessionQueueTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-queue-" + Guid.NewGuid().ToString("N"));
    private readonly FakeDirectory _sessions = new();
    private readonly FakeDelivery _delivery = new();
    private readonly FakeSpooler _spooler = new();
    private readonly FakeEvents _events = new();
    private readonly JobBuffer _buffer;

    public SessionQueueTests() => _buffer = new JobBuffer(_dir, harden: _ => { });

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private readonly FakeNotifier _notifier = new();

    private SessionQueue NewQueue(Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(_sessions, _delivery, _spooler, _buffer, _events, delay ?? ((_, _) => Task.CompletedTask),
            notifier: _notifier);

    private CapturedJob BufferedJob(uint id, System.Security.Principal.SecurityIdentifier owner)
    {
        string path;
        using (Stream s = _buffer.CreateFor(id, out path)) s.WriteByte(1);
        return Jobs.Make(id, owner, path: path);
    }

    [Fact]
    public async Task Two_users_deliver_concurrently()
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));
        _sessions.List.Add((2, Sids.Bob, true, Now));

        var aliceBlocked = new TaskCompletionSource<PrintResultMessage>(); // never completed
        _delivery.Handler = (job, _) => job.Owner == Sids.Alice
            ? aliceBlocked.Task
            : Task.FromResult(new PrintResultMessage(job.SpoolerJobId, PrintStatus.Received, 0, ""));

        var dispatcher = new JobDispatcher(() => NewQueue());
        _ = dispatcher.DispatchAsync(BufferedJob(1, Sids.Alice));
        Task bob = dispatcher.DispatchAsync(BufferedJob(2, Sids.Bob));

        await bob.WaitAsync(Timeout);

        Assert.Equal(new uint[] { 2 }, _spooler.Completed);
    }

    [Fact]
    public async Task Same_user_jobs_deliver_in_order()
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));

        var gate = new TaskCompletionSource();
        _delivery.Handler = async (job, _) =>
        {
            if (job.SpoolerJobId == 1) await gate.Task; // first job is slow
            return new PrintResultMessage(job.SpoolerJobId, PrintStatus.Received, 0, "");
        };

        SessionQueue queue = NewQueue();
        Task first = queue.EnqueueAsync(BufferedJob(1, Sids.Alice));
        Task second = queue.EnqueueAsync(BufferedJob(2, Sids.Alice));

        await Task.Delay(100);
        Assert.False(second.IsCompleted);
        Assert.Equal(new uint[] { 1 }, _delivery.Calls.Select(c => c.JobId).ToArray()); // 2 has not started

        gate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Timeout);

        Assert.Equal(new uint[] { 1, 2 }, _delivery.Calls.Select(c => c.JobId).ToArray());
        Assert.Equal(new uint[] { 1, 2 }, _spooler.Completed);
    }

    [Fact]
    public async Task No_session_for_60s_fails_job_with_exact_text_and_deletes_buffer()
    {
        CapturedJob job = BufferedJob(5, Sids.Alice);
        _sessions.List.Add((9, Sids.Bob, true, Now)); // someone else's session must not count

        TimeSpan waited = TimeSpan.Zero;
        SessionQueue queue = NewQueue((d, _) => { waited += d; return Task.CompletedTask; });

        await queue.EnqueueAsync(job).WaitAsync(Timeout);

        Assert.Equal(TimeSpan.FromSeconds(60), waited);
        Assert.Equal("PrintBridge: your PC is not connected", Assert.Single(_spooler.Failed).Text);
        Assert.Equal(5u, _spooler.Failed[0].Id);
        Assert.Equal((5u, "PrintBridge: your PC is not connected"), Assert.Single(_events.Entries));
        Assert.False(File.Exists(job.BufferPath));
        Assert.Empty(_delivery.Calls);
        Assert.Empty(_spooler.Completed);
    }

    [Fact]
    public async Task Session_appearing_within_60s_delivers()
    {
        CapturedJob job = BufferedJob(6, Sids.Alice);

        int delays = 0;
        SessionQueue queue = NewQueue((_, _) =>
        {
            if (++delays == 5) _sessions.List.Add((3, Sids.Alice, true, Now)); // 10 s in
            return Task.CompletedTask;
        });

        await queue.EnqueueAsync(job).WaitAsync(Timeout);

        Assert.Equal((6u, 3u), Assert.Single(_delivery.Calls));
        Assert.Equal(new uint[] { 6 }, _spooler.Completed);
        Assert.Empty(_spooler.Failed);
        Assert.Empty(_events.Entries);
        Assert.False(File.Exists(job.BufferPath));
    }

    [Fact]
    public async Task Not_connected_agent_is_retried_inside_the_60s_budget_then_delivers()
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));
        int attempts = 0;
        _delivery.OutcomeHandler = (j, _) => ++attempts < 4
            ? Task.FromResult(DeliveryOutcome.NotConnectedYet) // agent still being relaunched
            : Task.FromResult<DeliveryOutcome>(new PrintResultMessage(j.SpoolerJobId, PrintStatus.Received, 0, ""));
        CapturedJob job = BufferedJob(20, Sids.Alice);

        await NewQueue().EnqueueAsync(job).WaitAsync(Timeout);

        Assert.Equal(4, _delivery.Calls.Count);
        Assert.Equal(new uint[] { 20 }, _spooler.Completed);
        Assert.Empty(_spooler.Failed);
        Assert.False(File.Exists(job.BufferPath));
    }

    [Fact]
    public async Task Never_connected_agent_fails_after_60s_with_the_exact_not_connected_text()
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));
        _delivery.OutcomeHandler = (_, _) => Task.FromResult(DeliveryOutcome.NotConnectedYet);
        CapturedJob job = BufferedJob(21, Sids.Alice);

        TimeSpan waited = TimeSpan.Zero;
        await NewQueue((d, _) => { waited += d; return Task.CompletedTask; }).EnqueueAsync(job).WaitAsync(Timeout);

        Assert.InRange(waited, TimeSpan.FromSeconds(58), TimeSpan.FromSeconds(62));
        Assert.Equal("PrintBridge: your PC is not connected", Assert.Single(_spooler.Failed).Text);
        Assert.Equal((21u, "PrintBridge: your PC is not connected"), Assert.Single(_events.Entries));
        Assert.False(File.Exists(job.BufferPath));
        Assert.Empty(_spooler.Completed);
    }

    [Fact]
    public async Task A_failed_job_notifies_the_owners_session_and_not_someone_elses()
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));
        _sessions.List.Add((2, Sids.Bob, true, Now.AddMinutes(1)));
        _delivery.Handler = (j, _) =>
            Task.FromResult(new PrintResultMessage(j.SpoolerJobId, PrintStatus.PrinterNotFound, 0, "No such printer"));

        await NewQueue().EnqueueAsync(BufferedJob(30, Sids.Alice)).WaitAsync(Timeout);

        var note = Assert.Single(_notifier.Notes);
        Assert.Equal(1u, note.Session);
        Assert.Equal("PrintBridge", note.Title);
        Assert.Contains("doc", note.Message);
        Assert.Contains("No such printer", note.Message);
    }

    [Fact]
    public async Task A_not_connected_failure_notifies_the_owners_disconnected_session()
    {
        _sessions.List.Add((4, Sids.Alice, false, Now)); // disconnected: cannot receive the job, still holds a message

        TimeSpan ignored = TimeSpan.Zero;
        await NewQueue((d, _) => { ignored += d; return Task.CompletedTask; })
            .EnqueueAsync(BufferedJob(31, Sids.Alice)).WaitAsync(Timeout);

        var note = Assert.Single(_notifier.Notes);
        Assert.Equal(4u, note.Session);
        Assert.Contains("your PC is not connected", note.Message);
    }

    [Fact]
    public async Task A_delivered_job_notifies_nobody()
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));

        await NewQueue().EnqueueAsync(BufferedJob(32, Sids.Alice)).WaitAsync(Timeout);

        Assert.Empty(_notifier.Notes);
    }

    [Theory]
    [InlineData(PrintStatus.Received)]
    [InlineData(PrintStatus.Printed)]
    public async Task Received_or_printed_completes_and_deletes_buffer(PrintStatus status)
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));
        _delivery.Handler = (j, _) => Task.FromResult(new PrintResultMessage(j.SpoolerJobId, status, 1, ""));
        CapturedJob job = BufferedJob(7, Sids.Alice);

        await NewQueue().EnqueueAsync(job).WaitAsync(Timeout);

        Assert.Equal(new uint[] { 7 }, _spooler.Completed);
        Assert.Empty(_spooler.Failed);
        Assert.False(File.Exists(job.BufferPath));
    }

    [Fact]
    public async Task Other_status_fails_with_the_pcs_message_logs_and_deletes_buffer()
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));
        _delivery.Handler = (j, _) =>
            Task.FromResult(new PrintResultMessage(j.SpoolerJobId, PrintStatus.PrinterNotFound, 0, "No such printer"));
        CapturedJob job = BufferedJob(8, Sids.Alice);

        await NewQueue().EnqueueAsync(job).WaitAsync(Timeout);

        Assert.Equal((8u, "No such printer"), Assert.Single(_spooler.Failed));
        Assert.Equal((8u, "No such printer"), Assert.Single(_events.Entries));
        Assert.Empty(_spooler.Completed);
        Assert.False(File.Exists(job.BufferPath));
    }

    [Fact]
    public async Task Cancellation_deletes_the_buffer()
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));
        using var cts = new CancellationTokenSource();
        _delivery.Handler = (_, _) => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };
        CapturedJob job = BufferedJob(11, Sids.Alice);
        var queue = new SessionQueue(_sessions, _delivery, _spooler, _buffer, _events, (_, _) => Task.CompletedTask, cts.Token);

        await queue.EnqueueAsync(job).WaitAsync(Timeout);

        Assert.False(File.Exists(job.BufferPath));
        Assert.Empty(_spooler.Completed);
    }

    [Fact]
    public async Task A_queue_factory_that_throws_deletes_the_buffer_and_is_observed()
    {
        CapturedJob job = BufferedJob(12, Sids.Alice);
        var dispatcher = new JobDispatcher(() => throw new InvalidOperationException("boom"), _buffer);
        var source = new OneJobSource(job);

        await dispatcher.RunAsync(source, CancellationToken.None).WaitAsync(Timeout);
        for (int i = 0; i < 100 && File.Exists(job.BufferPath); i++) await Task.Delay(20);

        Assert.False(File.Exists(job.BufferPath));
    }

    private sealed class OneJobSource : ISpoolSource
    {
        private readonly CapturedJob _job;
        public OneJobSource(CapturedJob job) => _job = job;

        public async IAsyncEnumerable<CapturedJob> JobsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return _job;
        }
    }

    [Fact]
    public async Task A_throwing_delivery_fails_that_job_and_the_queue_carries_on()
    {
        _sessions.List.Add((1, Sids.Alice, true, Now));
        _delivery.Handler = (j, _) => j.SpoolerJobId == 1
            ? throw new IOException("channel dropped")
            : Task.FromResult(new PrintResultMessage(j.SpoolerJobId, PrintStatus.Received, 0, ""));

        SessionQueue queue = NewQueue();
        CapturedJob first = BufferedJob(1, Sids.Alice);
        Task t1 = queue.EnqueueAsync(first);
        Task t2 = queue.EnqueueAsync(BufferedJob(2, Sids.Alice));
        await Task.WhenAll(t1, t2).WaitAsync(Timeout);

        Assert.Equal(1u, Assert.Single(_spooler.Failed).Id);
        Assert.Equal(new uint[] { 2 }, _spooler.Completed);
        Assert.False(File.Exists(first.BufferPath));
    }

    private sealed class FakeNotifier : IUserNotifier
    {
        public List<(uint Session, string Title, string Message)> Notes { get; } = new();
        public void Notify(uint sessionId, string title, string message) { lock (Notes) Notes.Add((sessionId, title, message)); }
    }
}
