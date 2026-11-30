using System.Diagnostics;
using System.Runtime.Versioning;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>Where failures that the user will not see are recorded. Tests observe it through a fake.</summary>
public interface IEventSink
{
    void JobFailed(CapturedJob job, string reason);

    /// <summary>A spool connection could not be turned into a job (ambiguous or unidentifiable). <paramref name="jobId"/> is null when no single job could be named.</summary>
    void CaptureFailed(uint? jobId, string reason);
}

/// <summary>
/// Writes to the Windows event log under the PrintBridge source. Sizes and ids only: the document
/// name is user content and is deliberately left out.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsEventSink : IEventSink
{
    public void JobFailed(CapturedJob job, string reason) =>
        Write($"Print job {job.SpoolerJobId} ({job.Length} bytes) failed: {reason}");

    public void CaptureFailed(uint? jobId, string reason) =>
        Write(jobId is uint id ? $"Print job {id} could not be captured: {reason}" : $"A print job could not be captured: {reason}");

    private static void Write(string message)
    {
        try
        {
            using var log = new EventLog("Application") { Source = ProductIdentity.PrintBridge.EventLogSource };
            log.WriteEntry(message, EventLogEntryType.Warning);
        }
        catch (Exception ex)
        {
            // The event log being unavailable must not take the queue down with it.
            PrintLog.Logger.Warning(ex, "Could not write event log entry: {Message}", message);
        }
    }
}
