using ScanBridge.Protocol;

namespace PrintBridge.SessionAgent;

/// <summary>The PC refused or failed the handshake; the message says why and is safe to log.</summary>
public sealed class HandshakeException(string message) : IOException(message);

/// <summary>
/// The agent's half of HELLO / HELLO_ACK / AUTH_RESULT: a capability check, nothing more.
///
/// There is deliberately no shared key on this hop, as in ScanBridge (see the comments in
/// ScanBridge.SessionAgent's Relay.cs). The session secret lives only in the server's registry and
/// the PC cannot know the session id, so no MAC could be verified end to end. Trust comes from the
/// RDP virtual channel itself, which is encrypted and bound to this user's session, plus the
/// authentication of the PC-side plugin to the local agent (DPAPI secret and pipe ACL, Task 10).
///
/// The agent is the initiator; the PC answers (PcSession.AcceptAsync).
/// </summary>
public static class AgentHandshake
{
    public const PeerCapabilities Required =
        PeerCapabilities.XpsDocuments | PeerCapabilities.FlowControl | PeerCapabilities.Cancellation;

    /// <summary>Runs the handshake on a started channel. Throws <see cref="HandshakeException"/> on any refusal.</summary>
    public static async Task ConnectAsync(FrameChannel channel, string machineName, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        await channel.SendAsync(
            new HelloMessage(Wire.Version, PeerRole.SessionAgent, machineName, ChannelAuth.NewNonce(),
                PeerCapabilities.FlowControl | PeerCapabilities.Cancellation),
            0, timeout.Token).ConfigureAwait(false);

        Frame? ackFrame = await channel.ReadAsync(timeout.Token).ConfigureAwait(false);
        if (ackFrame is not { Type: MessageType.HelloAck } ackF)
            throw new HandshakeException("The PC did not answer the hello.");
        HelloAckMessage ack = Decode.Of(ackF, HelloAckMessage.Read);

        if (ack.NegotiatedVersion != Wire.Version)
            throw new HandshakeException(
                $"Protocol mismatch: server v{Wire.Version}, PC v{ack.NegotiatedVersion}.");

        if ((ack.Capabilities & Required) != Required)
        {
            // Tell the PC why we are leaving, so its log does not just show a dropped link.
            try
            {
                await channel.SendAsync(new DisconnectMessage(DisconnectReason.ProtocolError, "unsupported"),
                    0, timeout.Token).ConfigureAwait(false);
            }
            catch (IOException) { }
            throw new HandshakeException("unsupported: the PC cannot receive XPS print jobs.");
        }

        Frame? resultFrame = await channel.ReadAsync(timeout.Token).ConfigureAwait(false);
        if (resultFrame is not { Type: MessageType.AuthResult } resultF)
            throw new HandshakeException("The PC did not complete the handshake.");
        AuthResultMessage result = Decode.Of(resultF, AuthResultMessage.Read);
        if (result.Status != AuthStatus.Ok)
            throw new HandshakeException($"The PC refused the connection: {result.Detail}");
    }
}
