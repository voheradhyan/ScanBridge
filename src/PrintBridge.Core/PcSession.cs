using ScanBridge.Protocol;

namespace PrintBridge.Core;

/// <summary>
/// The PC end of a print connection: receives jobs, grants flow credit, answers, and prints.
///
/// Ordering is deliberate. <see cref="PrintStatus.Received"/> goes out the moment End has been
/// verified, before printing starts, because the server completes its spooler job on that answer
/// (spec 6.2); the real outcome follows as a second PrintResult once the printer has been tried.
/// Every assembler is aborted on any error, cancel or channel loss so no spill file outlives its
/// job, and disposed after printing.
/// </summary>
public sealed class PcSession
{
    /// <summary>Bytes held in memory per job before spilling to disk.</summary>
    public const long DefaultMemoryLimit = 256L * 1024 * 1024;

    private sealed record OpenJob(PrintJobBeginMessage Begin, JobAssembler Assembler);

    private readonly FrameChannel _channel;
    private readonly Func<PrintJobBeginMessage, Stream, CancellationToken, Task<PrintResultMessage>> _print;
    private readonly string _spillDir;
    private readonly long _memoryLimit;
    private readonly Func<string> _printerName;
    private readonly Dictionary<uint, OpenJob> _open = new();
    private readonly SemaphoreSlim _printOne = new(1, 1);
    private readonly List<Task> _printing = new();
    private readonly FlowController _credit = new();

    public PcSession(
        FrameChannel channel,
        Func<PrintJobBeginMessage, Stream, CancellationToken, Task<PrintResultMessage>> print,
        string spillDir,
        RecentJobs? recent = null,
        long memoryLimit = DefaultMemoryLimit,
        Func<string>? printerName = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _print = print ?? throw new ArgumentNullException(nameof(print));
        _spillDir = spillDir ?? throw new ArgumentNullException(nameof(spillDir));
        Recent = recent ?? new RecentJobs();
        _memoryLimit = memoryLimit;
        _printerName = printerName ?? (() => string.Empty);
    }

    public RecentJobs Recent { get; }

    /// <summary>
    /// Answers the agent's handshake (it is the initiator). Returns false, having refused the
    /// peer, when the key does not match or the protocol versions differ.
    /// </summary>
    public static async Task<bool> AcceptAsync(
        FrameChannel channel, byte[] key, uint sessionId, string machineName, CancellationToken ct)
    {
        var names = ProtocolNames.PrintBridge;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        Frame? helloFrame = await channel.ReadAsync(timeout.Token).ConfigureAwait(false);
        if (helloFrame is not { Type: MessageType.Hello } hello) return false;
        HelloMessage peer = Decode(hello, HelloMessage.Read);

        if (peer.ProtocolVersion != Wire.Version)
        {
            await channel.SendAsync(new AuthResultMessage(AuthStatus.VersionMismatch,
                $"This PC speaks protocol v{Wire.Version}; the server offered v{peer.ProtocolVersion}."),
                0, timeout.Token).ConfigureAwait(false);
            return false;
        }

        byte[] nonce = ChannelAuth.NewNonce();
        await channel.SendAsync(
            new HelloAckMessage(Wire.Version, PeerRole.PrintClient, machineName, nonce,
                PeerCapabilities.XpsDocuments | PeerCapabilities.FlowControl | PeerCapabilities.Cancellation),
            0, timeout.Token).ConfigureAwait(false);

        Frame? authFrame = await channel.ReadAsync(timeout.Token).ConfigureAwait(false);
        if (authFrame is not { Type: MessageType.Authenticate } auth) return false;
        AuthenticateMessage presented = Decode(auth, AuthenticateMessage.Read);

        byte[] expected = ChannelAuth.ComputeMac(key, initiator: true, names, peer.Nonce, nonce, sessionId);
        bool ok = ChannelAuth.Verify(expected, presented.Mac);

        byte[]? proof = ok
            ? ChannelAuth.ComputeMac(key, initiator: false, names, peer.Nonce, nonce, sessionId)
            : null;
        await channel.SendAsync(
            new AuthResultMessage(ok ? AuthStatus.Ok : AuthStatus.BadCredentials,
                ok ? string.Empty : "Shared secret mismatch.", proof),
            0, timeout.Token).ConfigureAwait(false);
        return ok;
    }

    /// <summary>Receives until the channel closes or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                Frame? frame = await _channel.ReadAsync(ct).ConfigureAwait(false);
                if (frame is not { } f) break;
                if (f.Type == MessageType.Disconnect) break;
                await HandleAsync(f, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            // Channel gone: nothing that has not reached End can ever finish.
            foreach (var job in _open.Values) job.Assembler.Abort();
            _open.Clear();

            Task[] running;
            lock (_printing) running = _printing.ToArray();
            try { await Task.WhenAll(running).ConfigureAwait(false); } catch { /* each job reports its own */ }
            _credit.Dispose();
        }
    }

    private async Task HandleAsync(Frame frame, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case MessageType.PrintJobBegin:
                await OnBeginAsync(Decode(frame, PrintJobBeginMessage.Read), ct).ConfigureAwait(false);
                break;
            case MessageType.PrintJobData:
                await OnDataAsync(Decode(frame, PrintJobDataMessage.Read), ct).ConfigureAwait(false);
                break;
            case MessageType.PrintJobEnd:
                await OnEndAsync(Decode(frame, PrintJobEndMessage.Read), ct).ConfigureAwait(false);
                break;
            case MessageType.PrintJobCancel:
                OnCancel(Decode(frame, PrintJobCancelMessage.Read));
                break;
        }
    }

    private async Task OnBeginAsync(PrintJobBeginMessage begin, CancellationToken ct)
    {
        if (begin.Format != DocumentFormat.Xps)
        {
            await ReplyAsync(begin.JobId, PrintStatus.InvalidDocument, "Only XPS documents are supported.", ct)
                .ConfigureAwait(false);
            return;
        }
        if (_open.ContainsKey(begin.JobId))
        {
            Reject(begin.JobId);
            await ReplyAsync(begin.JobId, PrintStatus.InvalidDocument, "Job id already in use.", ct)
                .ConfigureAwait(false);
            return;
        }
        _open[begin.JobId] = new OpenJob(begin, new JobAssembler(begin, _spillDir, _memoryLimit));
    }

    private async Task OnDataAsync(PrintJobDataMessage data, CancellationToken ct)
    {
        // Credit is returned for every data frame, including ones for a job we no longer want,
        // or the sender (which shares one window across jobs) would stall.
        int refill = _credit.Consume();

        if (_open.TryGetValue(data.JobId, out var job))
        {
            try
            {
                job.Assembler.Append(data);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Reject(data.JobId);
                bool bad = ex is ProtocolException;
                var status = bad ? PrintStatus.InvalidDocument : PrintStatus.PrinterError;
                await ReplyAsync(data.JobId, status, bad ? ex.Message : "Could not store the job.", ct)
                    .ConfigureAwait(false);
                Record(job.Begin, status, 0, "Job could not be received.");
            }
        }

        if (refill > 0)
            await _channel.SendAsync(new FlowCreditMessage(data.JobId, refill), 0, ct).ConfigureAwait(false);
    }

    private async Task OnEndAsync(PrintJobEndMessage end, CancellationToken ct)
    {
        if (!_open.Remove(end.JobId, out var job)) return; // rejected or cancelled earlier

        Stream document;
        try
        {
            document = job.Assembler.Complete(end);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            job.Assembler.Abort();
            await ReplyAsync(end.JobId, PrintStatus.InvalidDocument, ex.Message, ct).ConfigureAwait(false);
            Record(job.Begin, PrintStatus.InvalidDocument, 0, ex.Message);
            return;
        }

        await ReplyAsync(end.JobId, PrintStatus.Received, string.Empty, ct).ConfigureAwait(false);

        Task printing = Task.Run(() => PrintAsync(job, document, ct), CancellationToken.None);
        lock (_printing) _printing.Add(printing);
    }

    private async Task PrintAsync(OpenJob job, Stream document, CancellationToken ct)
    {
        PrintResultMessage result;
        try
        {
            await _printOne.WaitAsync(ct).ConfigureAwait(false);
            try { result = await _print(job.Begin, document, ct).ConfigureAwait(false); }
            finally { _printOne.Release(); }
        }
        catch (OperationCanceledException)
        {
            result = new PrintResultMessage(job.Begin.JobId, PrintStatus.Cancelled, 0, "Cancelled.");
        }
        catch (Exception ex)
        {
            result = new PrintResultMessage(job.Begin.JobId, PrintStatus.PrinterError, 0, ex.Message);
        }
        finally
        {
            job.Assembler.Dispose();
        }

        result = result with { JobId = job.Begin.JobId };
        Record(job.Begin, result.Status, result.PagesPrinted, result.Message);

        try { await _channel.SendAsync(result, 0, CancellationToken.None).ConfigureAwait(false); }
        catch { /* the channel is gone; the outcome is still in Recent */ }
    }

    private void OnCancel(PrintJobCancelMessage cancel)
    {
        if (!_open.Remove(cancel.JobId, out var job)) return; // already printing: too late to stop
        job.Assembler.Abort();
        Record(job.Begin, PrintStatus.Cancelled, 0, "Cancelled.");
    }

    private void Reject(uint jobId)
    {
        if (_open.Remove(jobId, out var job)) job.Assembler.Abort();
    }

    private Task ReplyAsync(uint jobId, PrintStatus status, string message, CancellationToken ct) =>
        _channel.SendAsync(new PrintResultMessage(jobId, status, 0, message), 0, ct);

    private void Record(PrintJobBeginMessage begin, PrintStatus status, int pages, string message) =>
        Recent.Add(new RecentJob(DateTime.Now, begin.DocumentName, _printerName(), pages, status, message));

    private delegate T Reader<T>(ref PayloadReader r);

    private static T Decode<T>(Frame frame, Reader<T> read)
    {
        var reader = frame.Reader();
        return read(ref reader);
    }
}
