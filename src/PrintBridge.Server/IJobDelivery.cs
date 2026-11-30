using ScanBridge.Protocol;

namespace PrintBridge.Server;

/// <summary>
/// Sends one buffered job to the PC behind a session and waits for its answer.
///
/// The PC answers with <see cref="PrintStatus.Received"/> as soon as it has the whole job, and the
/// server counts the job as done then; whether it printed is reported on the PC.
/// </summary>
public interface IJobDelivery
{
    Task<PrintResultMessage> DeliverAsync(CapturedJob job, uint sessionId, CancellationToken ct);
}
