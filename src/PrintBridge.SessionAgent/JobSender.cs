using System.Collections.Concurrent;
using ScanBridge.Protocol;

namespace PrintBridge.SessionAgent;

/// <summary>
/// Streams print jobs to the PC over an authenticated channel and waits for its answer.
///
/// Owns the channel's read side: it turns <c>FlowCredit</c> into sender credit and routes
/// <c>PrintResult</c> to the job that is waiting. <see cref="SendAsync"/> returns on the FIRST
/// result for a job (Received, or an earlier failure, ruling R3). The PC's later final result
/// for a job nobody is waiting on is raised through <see cref="FinalResult"/>.
/// </summary>
public sealed class JobSender
{
    /// <summary>Document bytes per frame: the Data message's fixed fields take 16 of the payload.</summary>
    private const int ChunkSize = Wire.MaxPayload - 16;

    private readonly FrameChannel _channel;
    private readonly FlowController _flow;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<PrintResultMessage>> _waiting = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="channel">Already started and past the handshake.</param>
    public JobSender(FrameChannel channel, FlowController flow)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _flow = flow ?? throw new ArgumentNullException(nameof(flow));
        _ = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>A PrintResult for a job whose SendAsync already returned (the PC's final outcome).</summary>
    public event Action<PrintResultMessage>? FinalResult;

    /// <summary>Completes when the channel to the PC has closed.</summary>
    public Task Closed => _closed.Task;

    public static PrintResultMessage ConnectionLost(uint jobId) =>
        new(jobId, PrintStatus.PrinterError, 0, "connection lost");

    /// <param name="totalBytes">Declared size so the PC can verify it; -1 when unknown.</param>
    public async Task<PrintResultMessage> SendAsync(
        uint jobId, string name, int copies, Stream data, CancellationToken ct, long totalBytes = -1)
    {
        if (totalBytes < 0 && data.CanSeek) totalBytes = data.Length - data.Position;

        var waiter = new TaskCompletionSource<PrintResultMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_waiting.TryAdd(jobId, waiter))
            throw new InvalidOperationException($"Job {jobId} is already being sent.");

        // Stops the send loop as soon as the PC answers early (it refused the job) or the channel
        // dies, even if the loop is parked waiting for credit that will now never arrive.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = waiter.Task.ContinueWith(_ => { try { stop.Cancel(); } catch (ObjectDisposedException) { } },
            TaskScheduler.Default);

        try
        {
            if (_closed.Task.IsCompleted || _channel.IsFaulted) return ConnectionLost(jobId);

            await _channel.SendAsync(
                new PrintJobBeginMessage(jobId, name, DocumentFormat.Xps, totalBytes, copies), 0, stop.Token)
                .ConfigureAwait(false);

            uint crc = Crc32.Seed;
            long offset = 0;
            var buffer = new byte[ChunkSize];
            while (true)
            {
                int read = await ReadFullAsync(data, buffer, stop.Token).ConfigureAwait(false);
                if (read == 0) break;

                await _flow.AcquireAsync(stop.Token).ConfigureAwait(false);
                var chunk = read == buffer.Length ? (byte[])buffer.Clone() : buffer.AsSpan(0, read).ToArray();
                crc = Crc32.Append(crc, chunk);
                await _channel.SendAsync(new PrintJobDataMessage(jobId, offset, chunk), 0, stop.Token)
                    .ConfigureAwait(false);
                offset += read;
            }

            await _channel.SendAsync(new PrintJobEndMessage(jobId, Crc32.Finish(crc)), 0, stop.Token)
                .ConfigureAwait(false);

            return await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryCancelAsync(jobId).ConfigureAwait(false);
            return new PrintResultMessage(jobId, PrintStatus.Cancelled, 0, "Cancelled.");
        }
        catch (OperationCanceledException) when (waiter.Task.IsCompleted)
        {
            return waiter.Task.Result; // the PC answered before we finished sending
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or ProtocolException)
        {
            if (waiter.Task.IsCompleted) return waiter.Task.Result;
            await TryCancelAsync(jobId).ConfigureAwait(false);
            return ConnectionLost(jobId);
        }
        finally
        {
            _waiting.TryRemove(jobId, out _);
        }
    }

    private async Task TryCancelAsync(uint jobId)
    {
        try
        {
            using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _channel.SendAsync(new PrintJobCancelMessage(jobId), 0, brief.Token).ConfigureAwait(false);
        }
        catch { /* the channel is gone; the PC aborts its assembler on close */ }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (await _channel.ReadAsync(CancellationToken.None).ConfigureAwait(false) is { } frame)
            {
                if (frame.Type == MessageType.Disconnect) break;
                if (frame.Type == MessageType.FlowCredit)
                {
                    _flow.Grant(Decode.Of(frame, FlowCreditMessage.Read).Frames);
                }
                else if (frame.Type == MessageType.PrintResult)
                {
                    var result = Decode.Of(frame, PrintResultMessage.Read);
                    if (_waiting.TryRemove(result.JobId, out var waiter)) waiter.TrySetResult(result);
                    else FinalResult?.Invoke(result);
                }
            }
        }
        catch { /* treated as a close below */ }

        _closed.TrySetResult();
        foreach (var (jobId, waiter) in _waiting) waiter.TrySetResult(ConnectionLost(jobId));
    }

    private static async Task<int> ReadFullAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await s.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
