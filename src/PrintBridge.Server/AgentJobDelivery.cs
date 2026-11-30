using System.IO.Pipes;
using PrintBridge.SessionAgent;
using ScanBridge.Common;
using ScanBridge.Protocol;

namespace PrintBridge.Server;

/// <summary>
/// The service end of the pipe to a session's print agent: connects to the pipe that session's
/// agent serves, pushes the buffered job as PrintJob frames and returns the PC's first answer
/// (Received, or an earlier failure; the final outcome is the agent's business, ruling R3).
///
/// Guards from review. The session's current user must be the job's owner, re-checked here
/// because a session id can be reused by a different user between routing and delivery. The process
/// serving the pipe is verified before a byte is sent (<see cref="IPipeServerVerifier"/>): pipe
/// names are global, so without that another user could squat the name and receive the document.
/// And the transfer has an inactivity timeout, so a PC that stops answering cannot hold the queue
/// forever while a large job over a slow link that is still moving is not cut off.
///
/// An absent pipe, or an agent with no link to the PC, is reported as
/// <see cref="DeliveryOutcome.NotConnectedYet"/> so the queue can retry within its 60 s budget.
/// </summary>
public sealed class AgentJobDelivery : IJobDelivery
{
    /// <summary>Document bytes per frame: the Data message's fixed fields take 16 of the payload.</summary>
    private const int ChunkSize = Wire.MaxPayload - 16;

    /// <summary>How long the transfer may make no progress (no frame sent) before it is failed.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    private readonly ISessionDirectory _sessions;
    private readonly IPipeServerVerifier _verifier;
    private readonly Func<string, CancellationToken, Task<Stream>> _connect;
    private readonly TimeSpan _timeout;

    /// <param name="connect">Opens the pipe by name. Defaults to a local named pipe; tests supply an in-memory stream.</param>
    /// <param name="verifier">Checks who serves the pipe once connected; there is deliberately no default.</param>
    /// <param name="timeout">How long the transfer may go without progress (2 minutes by default).</param>
    public AgentJobDelivery(
        ISessionDirectory sessions,
        IPipeServerVerifier verifier,
        Func<string, CancellationToken, Task<Stream>>? connect = null,
        TimeSpan? timeout = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _connect = connect ?? ConnectNamedPipeAsync;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<DeliveryOutcome> DeliverAsync(CapturedJob job, uint sessionId, CancellationToken ct)
    {
        uint id = job.SpoolerJobId;

        bool ownerMatches = false;
        foreach (var s in _sessions.Sessions())
            if (s.SessionId == sessionId) ownerMatches = s.User == job.Owner;
        if (!ownerMatches)
            return Fail(id, "session does not belong to the job's owner");

        // An inactivity deadline: re-armed after every frame that goes out.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);

        Task<PrintResultMessage>? answerTask = null;
        Stream? pipe = null;
        FrameChannel? channel = null;
        try
        {
            string name = ProtocolNames.PrintBridge.SessionPipeName(job.Owner.Value, sessionId);
            try
            {
                pipe = await _connect(name, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or FileNotFoundException or DirectoryNotFoundException)
            {
                // No agent is serving the pipe (not started yet, or just killed on a disconnect).
                PrintLog.Logger.Information("Job {JobId}: no print agent pipe for session {Session} yet.", id, sessionId);
                return DeliveryOutcome.NotConnectedYet;
            }

            // Before any byte of the document: is this really the owner's agent?
            string? refusal = _verifier.Verify(pipe, job.Owner.Value, sessionId);
            if (refusal is not null)
            {
                PrintLog.Logger.Error(
                    "Refused to send job {JobId} to the pipe for session {Session}: {Reason}.", id, sessionId, refusal);
                return Fail(id, "the print agent in your session could not be verified");
            }

            channel = new FrameChannel(pipe, ownsStream: false);
            channel.Start();

            await using var file = new FileStream(job.BufferPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

            await channel.SendAsync(
                new PrintJobBeginMessage(id, job.DocumentName, DocumentFormat.Xps, job.Length, job.Copies),
                0, deadline.Token).ConfigureAwait(false);
            deadline.CancelAfter(_timeout);

            // The first answer can arrive while we are still sending (the PC refused the job), so
            // read it concurrently and stop sending as soon as it does.
            Task<PrintResultMessage> answer = answerTask = ReadAnswerAsync(channel, id, deadline.Token);

            uint crc = Crc32.Seed;
            long offset = 0;
            var buffer = new byte[ChunkSize];
            while (!answer.IsCompleted)
            {
                int read = await file.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                if (read == 0) break;
                var chunk = buffer.AsSpan(0, read).ToArray();
                crc = Crc32.Append(crc, chunk);
                await channel.SendAsync(new PrintJobDataMessage(id, offset, chunk), 0, deadline.Token)
                    .ConfigureAwait(false);
                offset += read;
                deadline.CancelAfter(_timeout); // progress: the transfer is alive
            }

            if (!answer.IsCompleted)
            {
                await channel.SendAsync(new PrintJobEndMessage(id, Crc32.Finish(crc)), 0, deadline.Token)
                    .ConfigureAwait(false);
                deadline.CancelAfter(_timeout); // now waiting for the PC's answer
            }

            PrintResultMessage final = await answer.ConfigureAwait(false);
            return final.Status == PrintStatus.PrinterError && final.Message == JobPipeServer.NotConnectedMessage
                ? DeliveryOutcome.NotConnectedYet
                : final;
        }
        catch (OperationCanceledException)
        {
            await TryCancelAsync(channel, id).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return new PrintResultMessage(id, PrintStatus.Cancelled, 0, "Cancelled.");
            return Fail(id, "timed out sending the job to your PC");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or ProtocolException or UnauthorizedAccessException or TimeoutException)
        {
            await TryCancelAsync(channel, id).ConfigureAwait(false);

            // The agent closes the pipe right after answering, so the send can fail after a real
            // answer (the PC's own reason) has arrived. Give that answer, not a generic one.
            if (answerTask is not null)
            {
                try
                {
                    PrintResultMessage real = await answerTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                    if (real.Message == JobPipeServer.NotConnectedMessage) return DeliveryOutcome.NotConnectedYet;
                    if (real.Message != "connection lost") return real;
                }
                catch { /* no usable answer: fall through */ }
            }
            return Fail(id, "connection lost");
        }
        finally
        {
            if (channel is not null) await channel.DisposeAsync().ConfigureAwait(false);
            if (pipe is not null) await pipe.DisposeAsync().ConfigureAwait(false);
            // Observe the reader so a fault in it is never an unobserved task exception.
            if (answerTask is not null) { try { await answerTask.ConfigureAwait(false); } catch { } }
        }
    }

    private static async Task<PrintResultMessage> ReadAnswerAsync(FrameChannel channel, uint jobId, CancellationToken ct)
    {
        while (await channel.ReadAsync(ct).ConfigureAwait(false) is { } frame)
        {
            if (frame.Type != MessageType.PrintResult) continue;
            var result = Decode(frame);
            if (result.JobId == jobId) return result;
        }
        return Fail(jobId, "connection lost");
    }

    private static PrintResultMessage Decode(Frame frame)
    {
        var reader = frame.Reader();
        return PrintResultMessage.Read(ref reader);
    }

    private static async Task TryCancelAsync(FrameChannel? channel, uint jobId)
    {
        if (channel is null) return;
        try
        {
            using var brief = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await channel.SendAsync(new PrintJobCancelMessage(jobId), 0, brief.Token).ConfigureAwait(false);
        }
        catch { /* the agent aborts on pipe close anyway */ }
    }

    private static PrintResultMessage Fail(uint jobId, string message) =>
        new(jobId, PrintStatus.PrinterError, 0, message);

    private static async Task<Stream> ConnectNamedPipeAsync(string name, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(3_000, ct).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
