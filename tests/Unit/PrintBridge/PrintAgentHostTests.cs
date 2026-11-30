using System.Security.Cryptography;
using PrintBridge.Core;
using PrintBridge.SessionAgent;
using ScanBridge.Common;
using ScanBridge.Protocol;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

/// <summary>
/// The host's side of the link: a fake DVC plugin authenticates exactly as native/ScanBridge.DvcPlugin
/// does (Hello, MAC over both nonces with session id 0), then a fake server agent runs the capability
/// handshake and sends a job.
/// </summary>
internal static class Dec
{
    public delegate T Reader<T>(ref PayloadReader r);

    public static T Of<T>(Frame frame, Reader<T> read)
    {
        var reader = frame.Reader();
        return read(ref reader);
    }
}

public sealed class PrintAgentHostTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly string _spill = Path.Combine(Path.GetTempPath(), "pb-host-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _cts = new();

    public void Dispose()
    {
        _cts.Cancel();
        try { Directory.Delete(_spill, recursive: true); } catch (IOException) { }
    }

    private PrintAgentHost Host(byte[] secret,
        Func<PrintJobBeginMessage, Stream, CancellationToken, Task<PrintResultMessage>>? print = null,
        Func<byte[]>? stored = null) =>
        new(ProductIdentity.PrintBridge,
            print ?? ((b, _, _) => Task.FromResult(new PrintResultMessage(b.JobId, PrintStatus.Printed, 1, "ok"))),
            target: () => new PrintTargetInfoMessage("Office", true),
            spillDirectory: _spill, secret: secret, storedSecret: stored ?? (() => secret));

    /// <summary>The plugin's half of the handshake. Returns the host's AuthResult.</summary>
    private static async Task<AuthResultMessage> PluginAuthAsync(FrameChannel plugin, byte[] secret)
    {
        byte[] nonce = ChannelAuth.NewNonce();
        await plugin.SendAsync(new HelloMessage(Wire.Version, PeerRole.DvcPlugin, "pc", nonce,
            PeerCapabilities.FlowControl | PeerCapabilities.Cancellation), 0, CancellationToken.None);

        Frame? ack = await plugin.ReadAsync(CancellationToken.None);
        Assert.Equal(MessageType.HelloAck, ack!.Value.Type);
        HelloAckMessage ackMsg = Dec.Of(ack.Value, HelloAckMessage.Read);

        byte[] mac = ChannelAuth.ComputeMac(secret, true, ProtocolNames.PrintBridge, nonce, ackMsg.Nonce, 0);
        await plugin.SendAsync(new AuthenticateMessage(mac), 0, CancellationToken.None);

        Frame? result = await plugin.ReadAsync(CancellationToken.None);
        Assert.Equal(MessageType.AuthResult, result!.Value.Type);
        return Dec.Of(result.Value, AuthResultMessage.Read);
    }

    [Fact]
    public async Task Authenticated_plugin_then_server_handshake_then_target_info_then_a_job_prints()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        PrintJobBeginMessage? printed = null;
        var host = Host(secret, (b, _, _) =>
        {
            printed = b;
            return Task.FromResult(new PrintResultMessage(b.JobId, PrintStatus.Printed, 3, "ok"));
        });

        var link = new DuplexLink();
        Task serve = host.ServeAsync(link.A, _cts.Token);
        var far = new FrameChannel(link.B);
        far.Start();

        Assert.Equal(AuthStatus.Ok, (await PluginAuthAsync(far, secret)).Status);

        // From here the far end is the server's session agent, relayed through the plugin.
        await AgentHandshake.ConnectAsync(far, "server", _cts.Token);

        Frame? info = await far.ReadAsync(_cts.Token);
        Assert.Equal(MessageType.PrintTargetInfo, info!.Value.Type);
        PrintTargetInfoMessage target = Dec.Of(info.Value, PrintTargetInfoMessage.Read);
        Assert.Equal("Office", target.PrinterName);
        Assert.True(target.Online);
        Assert.Equal(1, host.ConnectedLinks);

        var sender = new JobSender(far, new FlowController());
        byte[] doc = new byte[100];
        var result = await sender.SendAsync(7, "doc", 1, new MemoryStream(doc), _cts.Token).WaitAsync(Wait);
        Assert.Equal(PrintStatus.Received, result.Status);

        link.Drop();
        await serve.WaitAsync(Wait);
        Assert.Equal(0, host.ConnectedLinks);
        Assert.Equal(7u, printed?.JobId);
    }

    [Fact]
    public async Task A_plugin_with_the_wrong_secret_is_refused()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        var host = Host(secret);

        var link = new DuplexLink();
        Task serve = host.ServeAsync(link.A, _cts.Token);
        var far = new FrameChannel(link.B);
        far.Start();

        AuthResultMessage result = await PluginAuthAsync(far, RandomNumberGenerator.GetBytes(32));

        Assert.Equal(AuthStatus.BadCredentials, result.Status);
        await serve.WaitAsync(Wait);
        Assert.Equal(0, host.ConnectedLinks);
    }

    [Fact]
    public async Task A_plugin_using_the_scanbridge_labels_is_refused()
    {
        // Same secret, wrong product: the MAC label binds the transcript to PrintBridge.
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        var host = Host(secret);

        var link = new DuplexLink();
        Task serve = host.ServeAsync(link.A, _cts.Token);
        var far = new FrameChannel(link.B);
        far.Start();

        byte[] nonce = ChannelAuth.NewNonce();
        await far.SendAsync(new HelloMessage(Wire.Version, PeerRole.DvcPlugin, "pc", nonce, PeerCapabilities.None), 0, _cts.Token);
        HelloAckMessage ack = Dec.Of((await far.ReadAsync(_cts.Token))!.Value, HelloAckMessage.Read);
        await far.SendAsync(new AuthenticateMessage(ChannelAuth.ComputeMac(secret, true, ProtocolNames.ScanBridge, nonce, ack.Nonce, 0)), 0, _cts.Token);

        AuthResultMessage result = Dec.Of((await far.ReadAsync(_cts.Token))!.Value, AuthResultMessage.Read);
        Assert.Equal(AuthStatus.BadCredentials, result.Status);
        await serve.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_key_the_registry_now_holds_is_adopted_when_the_peer_uses_it()
    {
        byte[] loaded = RandomNumberGenerator.GetBytes(32);
        byte[] stored = RandomNumberGenerator.GetBytes(32);
        var host = Host(loaded, stored: () => stored);

        var link = new DuplexLink();
        Task serve = host.ServeAsync(link.A, _cts.Token);
        var far = new FrameChannel(link.B);
        far.Start();

        Assert.Equal(AuthStatus.Ok, (await PluginAuthAsync(far, stored)).Status);

        link.Drop();
        await serve.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_throwing_print_path_is_reported_as_PrinterError_and_the_host_survives()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        var host = Host(secret, (_, _, _) => throw new InvalidOperationException("driver crashed"));

        var link = new DuplexLink();
        Task serve = host.ServeAsync(link.A, _cts.Token);
        var far = new FrameChannel(link.B);
        far.Start();

        await PluginAuthAsync(far, secret);
        await AgentHandshake.ConnectAsync(far, "server", _cts.Token);
        await far.ReadAsync(_cts.Token); // target info

        var finals = new TaskCompletionSource<PrintResultMessage>();
        var sender = new JobSender(far, new FlowController());
        sender.FinalResult += r => finals.TrySetResult(r);
        await sender.SendAsync(9, "doc", 1, new MemoryStream(new byte[10]), _cts.Token).WaitAsync(Wait);

        PrintResultMessage final = await finals.Task.WaitAsync(Wait);
        Assert.Equal(PrintStatus.PrinterError, final.Status);
        Assert.Equal(0, host.ActiveJobs);

        link.Drop();
        await serve.WaitAsync(Wait);
    }
}
