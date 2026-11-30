using System.Diagnostics;
using System.Runtime.Versioning;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>Where failures that the user will not see are recorded. Tests observe it through a fake.</summary>
public interface IEventSink
{
    void JobFailed(CapturedJob job, string reason);
}

/// <summary>
/// Writes to the Windows event log under the PrintBridge source. Sizes and ids only: the document
/// name is user content and is deliberately left out.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsEventSink : IEventSink
{
    public void JobFailed(CapturedJob job, string reason)
    {
        string message = $"Print job {job.SpoolerJobId} ({job.Length} bytes) failed: {reason}";
        try
        {
            using var log = new EventLog("Application") { Source = ProductIdentity.PrintBridge.EventLogSource };
            log.WriteEntry(message, EventLogEntryType.Warning);
        }
        catch (Exception ex)
        {
            // The event log being unavailable must not take the queue down with it.
            Log.Logger.Warning(ex, "Could not write event log entry: {Message}", message);
        }
    }
}
