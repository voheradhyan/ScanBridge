namespace ScanBridge.Protocol;

/// <summary>
/// Every name that appears on the wire or in an authentication transcript: the DVC channel, the
/// pipes, and the HMAC labels.
///
/// One record per product so a second product can reuse the protocol code without sharing a
/// single name with the first. A name that differed by even a byte from what a deployed peer
/// uses would make the two ends silently unable to talk (or, for the labels, fail every
/// handshake), which is why ScanBridge's values are pinned by tests rather than derived by
/// anything clever.
///
/// Lives in Protocol, not Common, because Common references Protocol and not the reverse.
/// </summary>
public sealed record ProtocolNames
{
    public required string Product { get; init; }
    public required string DvcChannelName { get; init; }
    public required string AgentPipeName { get; init; }
    public required string InitiatorLabel { get; init; }
    public required string ResponderLabel { get; init; }
    public required string LanInitiatorLabel { get; init; }
    public required string LanResponderLabel { get; init; }

    /// <summary>Per-session pipe between the session agent and the PC-side peer.</summary>
    public string SessionPipeName(string sid, uint sessionId) => $"{Product}.Session.{sid}.{sessionId}";

    public static ProtocolNames ScanBridge { get; } = For("ScanBridge");

    public static ProtocolNames PrintBridge { get; } = For("PrintBridge");

    /// <summary>
    /// The names used by code that has not been told which product it serves. Defaults to
    /// ScanBridge, which is what every pre-existing call site means. Product code that must
    /// name its own product should be handed a <see cref="ProtocolNames"/> instead of
    /// reading this.
    /// </summary>
    public static ProtocolNames Current { get; set; } = ScanBridge;

    private static ProtocolNames For(string product) => new()
    {
        Product = product,
        DvcChannelName = product,
        AgentPipeName = $"{product}.Agent",
        InitiatorLabel = $"{product}/v1/initiator",
        ResponderLabel = $"{product}/v1/responder",
        LanInitiatorLabel = $"{product}/v1/lan/initiator",
        LanResponderLabel = $"{product}/v1/lan/responder",
    };
}
