using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using ScanBridge.Common;
using ScanBridge.Protocol;

namespace PrintBridge.SessionAgent;

/// <summary>
/// The agent's end of the service-to-agent pipe. The service connects as the client and pushes a
/// job as PrintJobBegin / Data / End frames (the same messages as on the wire to the PC); the agent
/// feeds the bytes to <see cref="JobSender"/> and writes the PC's PrintResult back on the pipe.
/// A PrintJobCancel from the service cancels the transfer. Pipe backpressure is the flow control
/// on this hop: the agent only reads as fast as the PC grants credit.
/// </summary>
public static class JobPipeServer
{
    /// <summary>
    /// The text of the PrinterError answer an agent gives when it has no link to the PC. The service
    /// recognises it and treats the attempt as "not connected" (retry), not as a failed job.
    /// </summary>
    public const string NotConnectedMessage = "pc-not-connected";

    /// <summary>
    /// Serves <paramref name="pipeName"/> (ACL: SYSTEM plus the owner, from
    /// <see cref="SecurePipe.BuildSddl"/>) until cancelled. <paramref name="sender"/> returns the
    /// sender for the current PC connection, or null while the PC is not connected.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static async Task ServeAsync(
        string pipeName, SecurityIdentifier owner, Func<JobSender?> sender, CancellationToken ct)
    {
        bool first = true;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe = SecurePipe.Create(pipeName, owner, firstInstance: first);
            first = false;
            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                throw;
            }

            _ = Task.Run(async () =>
            {
                try { await HandleAsync(pipe, sender, ct).ConfigureAwait(false); }
                catch { /* one bad connection must not stop the listener */ }
                finally { await pipe.DisposeAsync().ConfigureAwait(false); }
            }, CancellationToken.None);
        }
    }

    /// <summary>Handles one job on one connection. Public so tests can drive it over an in-memory stream.</summary>
    public static async Task HandleAsync(Stream pipe, Func<JobSender?> sender, CancellationToken ct)
    {
        await using var channel = new FrameChannel(pipe, ownsStream: false);
        channel.Start();

        Frame? first = await channel.ReadAsync(ct).ConfigureAwait(false);
        if (first is not { Type: MessageType.PrintJobBegin } beginFrame) return;
        PrintJobBeginMessage begin = Decode.Of(beginFrame, PrintJobBeginMessage.Read);

        JobSender? target = sender();
        if (target is null)
        {
            await channel.SendAsync(
                new PrintResultMessage(begin.JobId, PrintStatus.PrinterError, 0, NotConnectedMessage), 0, ct)
                .ConfigureAwait(false);
            return;
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var source = new FrameDataStream(channel, begin.JobId, cancel.Cancel);

        PrintResultMessage result = await target
            .SendAsync(begin.JobId, begin.DocumentName, begin.Copies, source, cancel.Token, begin.TotalBytes)
            .ConfigureAwait(false);

        try { await channel.SendAsync(result, 0, CancellationToken.None).ConfigureAwait(false); }
        catch (IOException) { /* the service gave up and hung up */ }
    }

    /// <summary>
    /// Presents the Data frames of one job on the pipe as a plain stream that ends at PrintJobEnd.
    /// The End CRC is verified here so damage on the service hop is caught before it is sent on.
    /// </summary>
    private sealed class FrameDataStream : Stream
    {
        private readonly FrameChannel _channel;
        private readonly uint _jobId;
        private readonly Action _onCancel;
        private byte[] _current = Array.Empty<byte>();
        private int _pos;
        private uint _crc = Crc32.Seed;
        private bool _ended;

        public FrameDataStream(FrameChannel channel, uint jobId, Action onCancel)
        {
            _channel = channel;
            _jobId = jobId;
            _onCancel = onCancel;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (_pos >= _current.Length)
            {
                if (_ended) return 0;
                Frame? frame = await _channel.ReadAsync(ct).ConfigureAwait(false);
                if (frame is not { } f) throw new IOException("The service closed the pipe mid-job.");

                switch (f.Type)
                {
                    case MessageType.PrintJobData:
                        var data = Decode.Of(f, PrintJobDataMessage.Read);
                        if (data.JobId != _jobId) throw new ProtocolException("Data for another job on the pipe.");
                        _crc = Crc32.Append(_crc, data.Data);
                        _current = data.Data;
                        _pos = 0;
                        break;
                    case MessageType.PrintJobEnd:
                        var end = Decode.Of(f, PrintJobEndMessage.Read);
                        if (end.JobId != _jobId || end.Crc32 != Crc32.Finish(_crc))
                            throw new ProtocolException("The job was damaged between the service and the agent.");
                        _ended = true;
                        return 0;
                    case MessageType.PrintJobCancel:
                        _onCancel();
                        throw new OperationCanceledException();
                }
            }

            int n = Math.Min(buffer.Length, _current.Length - _pos);
            _current.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
