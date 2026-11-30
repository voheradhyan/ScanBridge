using ScanBridge.Protocol;

namespace PrintBridge.SessionAgent;

/// <summary>The PC refused or failed the handshake; the message says why and is safe to log.</summary>
public sealed class HandshakeException(string message) : IOException(message);

/// <summary>
/// The agent's half of HELLO / HELLO_ACK / AUTHENTICATE / AUTH_RESULT. The agent is the
/// initiator; the PC answers (see PcSession.AcceptAsync). Always uses
/// <see cref="ProtocolNames.PrintBridge"/> explicitly: one PC process hosts both products, so the
/// process-global name set must not be consulted.
/// </summary>
public static class AgentHandshake
{
    public const PeerCapabilities Required =
        PeerCapabilities.XpsDocuments | PeerCapabilities.FlowControl | PeerCapabilities.Cancellation;

    /// <summary>Runs the handshake on a started channel. Throws <see cref="HandshakeException"/> on any refusal.</summary>
    public static async Task ConnectAsync(
        FrameChannel channel, byte[] key, uint sessionId, string machineName, CancellationToken ct)
    {
        var names = ProtocolNames.PrintBridge;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        byte[] nonce = ChannelAuth.NewNonce();
        await channel.SendAsync(
            new HelloMessage(Wire.Version, PeerRole.SessionAgent, machineName, nonce,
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

        byte[] mac = ChannelAuth.ComputeMac(key, initiator: true, names, nonce, ack.Nonce, sessionId);
        await channel.SendAsync(new AuthenticateMessage(mac), 0, timeout.Token).ConfigureAwait(false);

        Frame? resultFrame = await channel.ReadAsync(timeout.Token).ConfigureAwait(false);
        if (resultFrame is not { Type: MessageType.AuthResult } resultF)
            throw new HandshakeException("The PC did not answer the authentication.");
        AuthResultMessage result = Decode.Of(resultF, AuthResultMessage.Read);

        if (result.Status != AuthStatus.Ok)
            throw new HandshakeException($"The PC refused the connection: {result.Detail}");

        byte[] expected = ChannelAuth.ComputeMac(key, initiator: false, names, nonce, ack.Nonce, sessionId);
        if (result.ResponderMac is null || !ChannelAuth.Verify(expected, result.ResponderMac))
            throw new HandshakeException("The PC could not prove it holds the shared key.");
    }
}
