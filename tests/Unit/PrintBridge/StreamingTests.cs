using System.IO.Pipelines;
using System.Security.Principal;
using PrintBridge.Core;
using PrintBridge.Server;
using PrintBridge.SessionAgent;
using ScanBridge.Protocol;
using ScanBridge.Tests.Unit.PrintBridgeServer;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

/// <summary>One end of an in-memory duplex link. Taps see every frame written; Drop simulates the link dying.</summary>
internal sealed class DuplexEnd : Stream
{
    private readonly Stream _in;
    private readonly Stream _out;
    private readonly Action<MessageType, byte[]>? _tap;
    internal volatile bool Dropped;

    public DuplexEnd(Stream input, Stream output, Action<MessageType, byte[]>? tap)
    {
        _in = input;
        _out = output;
        _tap = tap;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        Dropped ? 0 : await _in.ReadAsync(buffer, ct).ConfigureAwait(false);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (Dropped) throw new IOException("link dropped");
        if (_tap is not null && buffer.Length >= Wire.HeaderSize)
        {
            FrameCodec.ParseHeader(buffer.Span[..Wire.HeaderSize], out var type, out _);
            _tap(type, buffer.ToArray());
        }
        await _out.WriteAsync(buffer, ct).ConfigureAwait(false);
    }

    public override Task FlushAsync(CancellationToken ct) => Dropped ? Task.CompletedTask : _out.FlushAsync(ct);
    public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] b, int o, int c) => WriteAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
}

/// <summary>Two connected <see cref="DuplexEnd"/>s. The pipes buffer generously so only credit, not the transport, limits a sender.</summary>
internal sealed class DuplexLink
{
    private readonly Pipe _ab = new(new PipeOptions(pauseWriterThreshold: 64 << 20, resumeWriterThreshold: 32 << 20));
    private readonly Pipe _ba = new(new PipeOptions(pauseWriterThreshold: 64 << 20, resumeWriterThreshold: 32 << 20));

    public DuplexLink(Action<MessageType, byte[]>? tapA = null, Action<MessageType, byte[]>? tapB = null)
    {
        A = new DuplexEnd(_ba.Reader.AsStream(), _ab.Writer.AsStream(), tapA);
        B = new DuplexEnd(_ab.Reader.AsStream(), _ba.Writer.AsStream(), tapB);
    }

    public DuplexEnd A { get; }
    public DuplexEnd B { get; }

    /// <summary>
    /// The B end hangs up gracefully, like a pipe server that answers and exits: everything B already wrote
    /// stays readable by A, which then sees EOF. (<see cref="Drop"/> instead makes A's reads return EOF at
    /// once, discarding buffered data, which models a dying link, not a clean close.)
    /// </summary>
    public void CloseB() => _ba.Writer.Complete();

    public void Drop()
    {
        A.Dropped = true;
        B.Dropped = true;
        _ab.Writer.Complete(); // pending reads on both sides see EOF
        _ba.Writer.Complete();
    }
}

/// <summary>A source that yields some bytes and then waits until cancelled, like a job still being produced.</summary>
internal sealed class StallingStream(int firstBytes) : Stream
{
    private int _given;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_given >= firstBytes)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return 0;
        }
        int n = Math.Min(buffer.Length, firstBytes - _given);
        buffer.Span[..n].Fill(7);
        _given += n;
        return n;
    }

    public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}

public sealed class StreamingTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-stream-" + Guid.NewGuid().ToString("N"));
    private readonly List<IAsyncDisposable> _channels = new();
    private readonly CancellationTokenSource _stop = new();

    public StreamingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var c in _channels) { try { c.DisposeAsync().AsTask().Wait(2000); } catch { } }
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>A connected, authenticated sender and PC session.</summary>
    private sealed class Rig
    {
        public required DuplexLink Link;
        public required FrameChannel AgentChannel;
        public required FrameChannel PcChannel;
        public required JobSender Sender;
        public required PcSession Pc;
        public required Task PcLoop;
        public required string SpillDir;
        public readonly TaskCompletionSource<byte[]> Printed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<PrintResultMessage> Final = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PrintCalls;
    }

    private async Task<Rig> ConnectAsync(
        Action<MessageType, byte[]>? tapA = null, Action<MessageType, byte[]>? tapB = null,
        long memoryLimit = PcSession.DefaultMemoryLimit,
        Func<PrintJobBeginMessage, Stream, Task<PrintResultMessage>>? print = null)
    {
        var link = new DuplexLink(tapA, tapB);
        var agent = new FrameChannel(link.A, ownsStream: false);
        var pc = new FrameChannel(link.B, ownsStream: false);
        _channels.Add(agent);
        _channels.Add(pc);
        agent.Start();
        pc.Start();

        Task<bool> accept = PcSession.AcceptAsync(pc, "pc", _stop.Token);
        await AgentHandshake.ConnectAsync(agent, "server", _stop.Token);
        Assert.True(await accept);

        string spill = Path.Combine(_dir, "spill");
        Rig? rig = null;
        Func<PrintJobBeginMessage, Stream, CancellationToken, Task<PrintResultMessage>> delegate_ = async (b, s, ct) =>
        {
            Interlocked.Increment(ref rig!.PrintCalls);
            if (print is not null) return await print(b, s);
            var ms = new MemoryStream();
            await s.CopyToAsync(ms, ct);
            rig!.Printed.TrySetResult(ms.ToArray());
            return new PrintResultMessage(b.JobId, PrintStatus.Printed, 1, "");
        };

        var session = new PcSession(pc, delegate_, spill, memoryLimit: memoryLimit, printerName: () => "Test Printer");
        var sender = new JobSender(agent, new FlowController());
        rig = new Rig
        {
            Link = link, AgentChannel = agent, PcChannel = pc, Sender = sender, Pc = session,
            SpillDir = spill, PcLoop = Task.Run(() => session.RunAsync(_stop.Token)),
        };
        sender.FinalResult += r => rig.Final.TrySetResult(r);
        return rig;
    }

    private static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        for (int i = 0; i < 300; i++)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    private static bool SpillExists(string dir) => Directory.Exists(dir) && Directory.EnumerateFiles(dir).Any();

    [Fact]
    public async Task Ten_megabyte_job_arrives_byte_identical()
    {
        var rig = await ConnectAsync();
        var data = new byte[10 * 1024 * 1024];
        new Random(11).NextBytes(data);

        var first = await rig.Sender.SendAsync(1, "big.xps", 1, new MemoryStream(data), _stop.Token);

        Assert.Equal(PrintStatus.Received, first.Status);
        Assert.Equal(data, await rig.Printed.Task.WaitAsync(Wait));
        var final = await rig.Final.Task.WaitAsync(Wait);
        Assert.Equal(PrintStatus.Printed, final.Status);
    }

    [Fact]
    public async Task Sender_never_exceeds_credit_window()
    {
        long dataSent = 0, creditGranted = 0, maxOutstanding = 0;
        var gate = new object();
        var rig = await ConnectAsync(
            tapA: (type, frame) =>
            {
                if (type != MessageType.PrintJobData) return;
                lock (gate)
                {
                    dataSent++;
                    maxOutstanding = Math.Max(maxOutstanding, dataSent - creditGranted);
                }
            },
            tapB: (type, frame) =>
            {
                if (type != MessageType.FlowCredit) return;
                // Counted when the PC writes it, which is never later than the sender sees it,
                // so outstanding is never understated.
                int frames = BitConverter.ToInt32(frame, Wire.HeaderSize + 4);
                lock (gate) creditGranted += frames;
            });

        var data = new byte[10 * 1024 * 1024];
        new Random(5).NextBytes(data);
        await rig.Sender.SendAsync(2, "w.xps", 1, new MemoryStream(data), _stop.Token);

        lock (gate)
        {
            Assert.True(dataSent > Wire.DefaultCreditWindow * 2, $"only {dataSent} frames sent");
            Assert.True(maxOutstanding <= Wire.DefaultCreditWindow, $"{maxOutstanding} unacknowledged frames");
            Assert.True(maxOutstanding > 0);
        }
    }

    [Fact]
    public async Task Cancel_mid_stream_prints_nothing_and_deletes_spill()
    {
        var rig = await ConnectAsync(memoryLimit: 1024);
        using var cancel = new CancellationTokenSource();

        Task<PrintResultMessage> send = rig.Sender.SendAsync(3, "c.xps", 1, new StallingStream(200_000), cancel.Token);
        Assert.True(await EventuallyAsync(() => SpillExists(rig.SpillDir)), "the PC never spilled to disk");

        cancel.Cancel();
        var result = await send.WaitAsync(Wait);

        Assert.Equal(PrintStatus.Cancelled, result.Status);
        Assert.True(await EventuallyAsync(() => !SpillExists(rig.SpillDir)), "spill file was left behind");
        Assert.Equal(0, rig.PrintCalls);
        Assert.Equal(PrintStatus.Cancelled, Assert.Single(rig.Pc.Recent.Items).Status);
    }

    [Fact]
    public async Task Channel_drop_mid_stream_aborts_assembly_and_sender_reports_connection_lost()
    {
        var rig = await ConnectAsync(memoryLimit: 1024);

        Task<PrintResultMessage> send = rig.Sender.SendAsync(4, "d.xps", 1, new StallingStream(200_000), _stop.Token);
        Assert.True(await EventuallyAsync(() => SpillExists(rig.SpillDir)), "the PC never spilled to disk");

        rig.Link.Drop();
        var result = await send.WaitAsync(Wait);
        await rig.PcLoop.WaitAsync(Wait);

        Assert.Equal(PrintStatus.PrinterError, result.Status);
        Assert.Equal("connection lost", result.Message);
        Assert.False(SpillExists(rig.SpillDir), "spill file was left behind");
        Assert.Equal(0, rig.PrintCalls);

        // A job sent after the drop fails the same way instead of hanging.
        var later = await rig.Sender.SendAsync(5, "e.xps", 1, new MemoryStream(new byte[10]), _stop.Token);
        Assert.Equal("connection lost", later.Message);
    }

    [Fact]
    public async Task Print_failure_is_recorded_in_recent_jobs_with_message()
    {
        var rig = await ConnectAsync(print: (b, s) =>
            Task.FromResult(new PrintResultMessage(b.JobId, PrintStatus.PrinterError, 0, "Paper jam")));

        var first = await rig.Sender.SendAsync(6, "jam.xps", 1, new MemoryStream(new byte[100]), _stop.Token);
        Assert.Equal(PrintStatus.Received, first.Status);

        var final = await rig.Final.Task.WaitAsync(Wait);
        Assert.Equal(PrintStatus.PrinterError, final.Status);
        var job = Assert.Single(rig.Pc.Recent.Items);
        Assert.Equal(PrintStatus.PrinterError, job.Status);
        Assert.Equal("Paper jam", job.Message);
        Assert.Equal("jam.xps", job.Document);
        Assert.Equal("Test Printer", job.Printer);
    }

    [Fact]
    public async Task A_throwing_print_delegate_is_reported_as_a_printer_error()
    {
        var rig = await ConnectAsync(print: (b, s) => throw new InvalidOperationException("driver crashed"));

        await rig.Sender.SendAsync(7, "x.xps", 1, new MemoryStream(new byte[10]), _stop.Token);
        var final = await rig.Final.Task.WaitAsync(Wait);

        Assert.Equal(PrintStatus.PrinterError, final.Status);
        Assert.Equal("driver crashed", final.Message);
    }

    [Fact]
    public void Recent_jobs_keeps_newest_20()
    {
        var recent = new RecentJobs();
        int changes = 0;
        recent.Changed += () => changes++;

        for (int i = 0; i < 25; i++)
            recent.Add(new RecentJob(DateTime.Now, $"doc{i}", "p", 1, PrintStatus.Printed, ""));

        Assert.Equal(20, recent.Items.Count);
        Assert.Equal("doc24", recent.Items[0].Document);
        Assert.Equal("doc5", recent.Items[^1].Document);
        Assert.Equal(25, changes);
    }

    [Fact]
    public async Task Peer_without_xps_capability_is_refused()
    {
        var link = new DuplexLink();
        var agent = new FrameChannel(link.A, ownsStream: false);
        var pc = new FrameChannel(link.B, ownsStream: false);
        _channels.Add(agent);
        _channels.Add(pc);
        agent.Start();
        pc.Start();

        Task connect = AgentHandshake.ConnectAsync(agent, "server", _stop.Token);

        Frame? hello = await pc.ReadAsync(_stop.Token);
        Assert.Equal(MessageType.Hello, hello!.Value.Type);
        await pc.SendAsync(new HelloAckMessage(Wire.Version, PeerRole.PrintClient, "old-pc",
            ChannelAuth.NewNonce(), PeerCapabilities.FlowControl | PeerCapabilities.Cancellation), 0, _stop.Token);

        var ex = await Assert.ThrowsAsync<HandshakeException>(() => connect.WaitAsync(Wait));
        Assert.Contains("unsupported", ex.Message);

        Frame? bye = await pc.ReadAsync(_stop.Token);
        Assert.Equal(MessageType.Disconnect, bye!.Value.Type);
        Assert.Equal("unsupported", DecodeDisconnect(bye.Value).Detail);
    }

    [Fact]
    public async Task Keyless_handshake_succeeds_with_xps_capable_peer()
    {
        var rig = await ConnectAsync(); // ConnectAsync asserts both halves of the handshake completed
        var result = await rig.Sender.SendAsync(20, "k.xps", 1, new MemoryStream(new byte[50]), _stop.Token);
        Assert.Equal(PrintStatus.Received, result.Status);
    }

    [Fact]
    public async Task A_late_final_result_for_job_one_is_not_taken_as_job_twos_answer()
    {
        var release = new TaskCompletionSource();
        var rig = await ConnectAsync(print: async (b, s) =>
        {
            if (b.JobId == 30) await release.Task;
            return new PrintResultMessage(b.JobId, PrintStatus.Printed, 1, "");
        });

        var first = await rig.Sender.SendAsync(30, "one.xps", 1, new MemoryStream(new byte[10]), _stop.Token);
        Assert.Equal(PrintStatus.Received, first.Status);

        using var cancel = new CancellationTokenSource();
        Task<PrintResultMessage> second = rig.Sender.SendAsync(31, "two.xps", 1, new StallingStream(100), cancel.Token);

        release.SetResult();
        var final = await rig.Final.Task.WaitAsync(Wait);
        Assert.Equal(30u, final.JobId);
        Assert.False(second.IsCompleted, "job 2 took job 1's final result as its answer");

        cancel.Cancel();
        Assert.Equal(PrintStatus.Cancelled, (await second.WaitAsync(Wait)).Status);
    }

    [Fact]
    public async Task Cancel_after_end_but_before_received_returns_cancelled_and_the_link_survives()
    {
        using var cancel = new CancellationTokenSource();
        var rig = await ConnectAsync(tapA: (type, _) =>
        {
            if (type == MessageType.PrintJobEnd) cancel.Cancel();
        });

        var result = await rig.Sender.SendAsync(40, "late.xps", 1, new MemoryStream(new byte[2000]), cancel.Token);

        Assert.Equal(PrintStatus.Cancelled, result.Status);
        Assert.True(await EventuallyAsync(() => !SpillExists(rig.SpillDir)));
        var next = await rig.Sender.SendAsync(41, "next.xps", 1, new MemoryStream(new byte[10]), _stop.Token);
        Assert.Equal(PrintStatus.Received, next.Status);
    }

    [Fact]
    public async Task Disconnect_from_the_pc_fails_a_waiting_job_with_connection_lost()
    {
        var rig = await ConnectAsync();
        Task<PrintResultMessage> send = rig.Sender.SendAsync(50, "d.xps", 1, new StallingStream(100), _stop.Token);
        await Task.Delay(100);
        await rig.PcChannel.SendAsync(new DisconnectMessage(DisconnectReason.Shutdown, ""), 0, _stop.Token);
        Assert.Equal("connection lost", (await send.WaitAsync(Wait)).Message);
    }

    [Fact]
    public async Task Pipe_server_forwards_a_job_to_the_pc_and_returns_its_answer()
    {
        var rig = await ConnectAsync();
        var pipe = new DuplexLink();
        var served = Task.Run(() => JobPipeServer.HandleAsync(pipe.B, () => rig.Sender, _stop.Token));
        var service = new FrameChannel(pipe.A, ownsStream: false);
        _channels.Add(service);
        service.Start();

        var data = new byte[100_000];
        new Random(9).NextBytes(data);
        await service.SendAsync(new PrintJobBeginMessage(60, "p.xps", DocumentFormat.Xps, data.Length, 1), 0, _stop.Token);
        for (int off = 0; off < data.Length; off += 25_000)
            await service.SendAsync(new PrintJobDataMessage(60, off, data[off..Math.Min(off + 25_000, data.Length)]), 0, _stop.Token);
        await service.SendAsync(new PrintJobEndMessage(60, Crc32.Compute(data)), 0, _stop.Token);

        Frame? answer = await service.ReadAsync(_stop.Token).WaitAsync(Wait);
        var result = DecodeResult(answer!.Value);
        Assert.Equal(PrintStatus.Received, result.Status);
        Assert.Equal(data, await rig.Printed.Task.WaitAsync(Wait));
        await served.WaitAsync(Wait);
    }

    private static PrintResultMessage DecodeResult(Frame f)
    {
        var r = f.Reader();
        return PrintResultMessage.Read(ref r);
    }

    [Fact]
    public async Task Non_xps_document_is_answered_invalid_document()
    {
        var rig = await ConnectAsync();
        var seen = new TaskCompletionSource<PrintResultMessage>();
        rig.Sender.FinalResult += r => seen.TrySetResult(r); // nobody is waiting on job 9, so its answer lands here

        await rig.AgentChannel.SendAsync(
            new PrintJobBeginMessage(9, "a.pdf", DocumentFormat.Pdf, 4, 1), 0, _stop.Token);
        await rig.AgentChannel.SendAsync(new PrintJobDataMessage(9, 0, new byte[4]), 0, _stop.Token);

        var result = await seen.Task.WaitAsync(Wait);
        Assert.Equal(9u, result.JobId);
        Assert.Equal(PrintStatus.InvalidDocument, result.Status);
        Assert.Equal(0, rig.PrintCalls);
    }

    [Fact]
    public async Task Corrupt_transfer_is_refused_and_leaves_no_spill()
    {
        var rig = await ConnectAsync(memoryLimit: 1024);
        var seen = new TaskCompletionSource<PrintResultMessage>();
        rig.Sender.FinalResult += r => seen.TrySetResult(r);

        await rig.AgentChannel.SendAsync(new PrintJobBeginMessage(10, "a.xps", DocumentFormat.Xps, 4096, 1), 0, _stop.Token);
        await rig.AgentChannel.SendAsync(new PrintJobDataMessage(10, 0, new byte[4096]), 0, _stop.Token);
        await rig.AgentChannel.SendAsync(new PrintJobEndMessage(10, 0x1234), 0, _stop.Token); // wrong CRC

        var result = await seen.Task.WaitAsync(Wait);
        Assert.Equal(PrintStatus.InvalidDocument, result.Status);
        Assert.True(await EventuallyAsync(() => !SpillExists(rig.SpillDir)));
        Assert.Equal(0, rig.PrintCalls);
    }

    // ---- service side: AgentJobDelivery -> pipe -> JobPipeServer -> JobSender -> PcSession ----

    private sealed class OneSession(uint id, SecurityIdentifier user) : ISessionDirectory
    {
        public IReadOnlyList<(uint SessionId, SecurityIdentifier User, bool Connected, DateTime LastActivityUtc)> Sessions() =>
            new[] { (id, user, true, DateTime.UtcNow) };
    }

    private CapturedJob JobFile(byte[] content, SecurityIdentifier owner)
    {
        string path = Path.Combine(_dir, "job" + Guid.NewGuid().ToString("N") + ".spool");
        File.WriteAllBytes(path, content);
        return new CapturedJob(42, owner, 3, "doc", 2, path, content.Length);
    }

    [Fact]
    [Trait("Platform", "Windows")] // SecurityIdentifier is Windows-only
    public async Task Delivery_pushes_the_buffered_job_through_the_agent_to_the_pc()
    {
        var rig = await ConnectAsync();
        var data = new byte[300_000];
        new Random(3).NextBytes(data);
        var job = JobFile(data, Sids.Alice);

        var delivery = new AgentJobDelivery(new OneSession(3, Sids.Alice), new FakeVerifier(), (name, ct) =>
        {
            Assert.Equal($"PrintBridge.Session.{Sids.Alice.Value}.3", name);
            var pipe = new DuplexLink();
            _ = Task.Run(() => JobPipeServer.HandleAsync(pipe.B, () => rig.Sender, _stop.Token));
            return Task.FromResult<Stream>(pipe.A);
        });

        var result = (await delivery.DeliverAsync(job, 3, _stop.Token)).Result!;

        Assert.Equal(PrintStatus.Received, result.Status);
        Assert.Equal(42u, result.JobId);
        Assert.Equal(data, await rig.Printed.Task.WaitAsync(Wait));
    }

    [Fact]
    [Trait("Platform", "Windows")] // SecurityIdentifier is Windows-only
    public async Task Delivery_refuses_a_session_owned_by_someone_else()
    {
        bool connected = false;
        var job = JobFile(new byte[10], Sids.Alice);
        var delivery = new AgentJobDelivery(new OneSession(3, Sids.Bob), new FakeVerifier(), (n, ct) =>
        {
            connected = true;
            return Task.FromResult<Stream>(new DuplexLink().A);
        });

        var result = (await delivery.DeliverAsync(job, 3, _stop.Token)).Result!;

        Assert.Equal(PrintStatus.PrinterError, result.Status);
        Assert.False(connected);
    }

    [Fact]
    [Trait("Platform", "Windows")] // SecurityIdentifier is Windows-only
    public async Task Delivery_gives_up_when_the_whole_job_takes_too_long()
    {
        var link = new DuplexLink(); // nobody answers on the far end
        var job = JobFile(new byte[1000], Sids.Alice);
        var delivery = new AgentJobDelivery(new OneSession(3, Sids.Alice), new FakeVerifier(),
            (n, ct) => Task.FromResult<Stream>(link.A), timeout: TimeSpan.FromMilliseconds(300));

        var result = (await delivery.DeliverAsync(job, 3, _stop.Token)).Result!;

        Assert.Equal(PrintStatus.PrinterError, result.Status);
        Assert.Contains("timed out", result.Message);
    }

    [Fact]
    [Trait("Platform", "Windows")] // SecurityIdentifier is Windows-only
    public async Task Delivery_reports_connection_lost_when_the_agent_hangs_up()
    {
        var link = new DuplexLink();
        var job = JobFile(new byte[1000], Sids.Alice);
        var delivery = new AgentJobDelivery(new OneSession(3, Sids.Alice), new FakeVerifier(), (n, ct) =>
        {
            _ = Task.Run(async () => { await Task.Delay(100); link.Drop(); });
            return Task.FromResult<Stream>(link.A);
        });

        var result = (await delivery.DeliverAsync(job, 3, _stop.Token)).Result!;

        Assert.Equal(PrintStatus.PrinterError, result.Status);
        Assert.Equal("connection lost", result.Message);
    }

    [Fact]
    [Trait("Platform", "Windows")] // SecurityIdentifier is Windows-only
    public async Task Delivery_refuses_a_pipe_server_the_verifier_rejects_and_sends_nothing()
    {
        var link = new DuplexLink();
        var job = JobFile(new byte[1000], Sids.Alice);
        var verifier = new FakeVerifier { Refusal = "the pipe server does not run as the job's owner" };
        var delivery = new AgentJobDelivery(new OneSession(3, Sids.Alice), verifier,
            (n, ct) => Task.FromResult<Stream>(link.A));

        var outcome = await delivery.DeliverAsync(job, 3, _stop.Token);

        Assert.False(outcome.NotConnected);
        Assert.Equal(PrintStatus.PrinterError, outcome.Result!.Status);
        Assert.Equal(1, verifier.Calls);
        // Nothing was written towards the squatter: the far end sees no frame.
        var far = new FrameChannel(link.B, ownsStream: false);
        far.Start();
        using var brief = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await far.ReadAsync(brief.Token));
    }

    [Fact]
    [Trait("Platform", "Windows")] // SecurityIdentifier is Windows-only
    public async Task Delivery_reports_not_connected_when_the_pipe_is_absent()
    {
        var job = JobFile(new byte[10], Sids.Alice);
        var delivery = new AgentJobDelivery(new OneSession(3, Sids.Alice), new FakeVerifier(),
            (n, ct) => throw new TimeoutException());

        var outcome = await delivery.DeliverAsync(job, 3, _stop.Token);

        Assert.True(outcome.NotConnected);
        Assert.Null(outcome.Result);
    }

    [Fact]
    [Trait("Platform", "Windows")] // SecurityIdentifier is Windows-only
    public async Task Delivery_reports_not_connected_when_the_agent_has_no_link_to_the_pc()
    {
        var job = JobFile(new byte[1000], Sids.Alice);
        var delivery = new AgentJobDelivery(new OneSession(3, Sids.Alice), new FakeVerifier(), (n, ct) =>
        {
            var pipe = new DuplexLink();
            _ = Task.Run(() => JobPipeServer.HandleAsync(pipe.B, () => null, _stop.Token));
            return Task.FromResult<Stream>(pipe.A);
        });

        var outcome = await delivery.DeliverAsync(job, 3, _stop.Token);

        Assert.True(outcome.NotConnected);
    }

    [Fact]
    [Trait("Platform", "Windows")] // SecurityIdentifier is Windows-only
    public async Task Delivery_returns_the_pcs_real_reason_even_when_the_agent_hangs_up_right_after()
    {
        var link = new DuplexLink();
        var job = JobFile(new byte[200_000], Sids.Alice);
        var delivery = new AgentJobDelivery(new OneSession(3, Sids.Alice), new FakeVerifier(), (n, ct) =>
        {
            _ = Task.Run(async () =>
            {
                var agent = new FrameChannel(link.B, ownsStream: false);
                agent.Start();
                await agent.ReadAsync(_stop.Token); // the Begin frame
                await agent.SendAsync(new PrintResultMessage(42, PrintStatus.PrinterNotFound, 0, "No such printer"), 0, _stop.Token);
                link.CloseB(); // the agent exits right after answering
            });
            return Task.FromResult<Stream>(link.A);
        });

        var result = (await delivery.DeliverAsync(job, 3, _stop.Token)).Result!;

        Assert.Equal(PrintStatus.PrinterNotFound, result.Status);
        Assert.Equal("No such printer", result.Message);
    }

    private static DisconnectMessage DecodeDisconnect(Frame f)
    {
        var r = f.Reader();
        return DisconnectMessage.Read(ref r);
    }
}
