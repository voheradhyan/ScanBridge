using ScanBridge.Protocol;

namespace PrintBridge.Server;

/// <summary>
/// What one delivery attempt came to: the PC's answer, or "not connected" (the session's agent pipe
/// is absent or the agent has no link to the PC). Not-connected is retryable inside the queue's
/// 60 s budget; anything else is final.
/// </summary>
public sealed record DeliveryOutcome(PrintResultMessage? Result, bool NotConnected)
{
    public static DeliveryOutcome NotConnectedYet { get; } = new(null, true);

    public static implicit operator DeliveryOutcome(PrintResultMessage result) => new(result, false);
}

/// <summary>
/// Sends one buffered job to the PC behind a session and waits for its answer.
///
/// The PC answers with <see cref="PrintStatus.Received"/> as soon as it has the whole job, and the
/// server counts the job as done then; whether it printed is reported on the PC.
/// </summary>
public interface IJobDelivery
{
    Task<DeliveryOutcome> DeliverAsync(CapturedJob job, uint sessionId, CancellationToken ct);
}
