using System.Diagnostics;
using System.Runtime.Versioning;
using ScanBridge.Common;
using ScanBridge.Protocol;

namespace PrintBridge.SessionAgent;

/// <summary>
/// Records the PC's final outcome for a job the server already counted as delivered (ruling R3).
///
/// Sizes and ids only. A failure goes to the user's log and also to the Windows event log under the
/// PrintBridge source, where an administrator looks. This process runs as the user and cannot create
/// an event source, so the installer registers it; if it is missing the write fails and the entry
/// survives in the log file alone.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FinalResultReporter
{
    private readonly Serilog.ILogger _log;
    private readonly Action<string> _eventLog;

    /// <param name="eventLog">Writes one error entry. Defaults to the PrintBridge event source; tests supply a fake.</param>
    public FinalResultReporter(Serilog.ILogger log, Action<string>? eventLog = null)
    {
        _log = log;
        _eventLog = eventLog ?? WriteToEventLog;
    }

    public static bool IsFailure(PrintStatus status) => status is not (PrintStatus.Received or PrintStatus.Printed);

    public void Report(PrintResultMessage r)
    {
        if (r.Status == PrintStatus.Received)
        {
            _log.Debug("Late Received for job {JobId} ignored.", r.JobId);
        }
        else if (r.Status == PrintStatus.Printed)
        {
            _log.Information("Job {JobId} printed ({Pages} pages).", r.JobId, r.PagesPrinted);
        }
        else
        {
            _log.Error("Job {JobId} did not print: {Status} {Message}", r.JobId, r.Status, r.Message);
            try
            {
                _eventLog($"Print job {r.JobId} did not print on the PC: {r.Status}. {r.Message}");
            }
            catch (Exception ex)
            {
                _log.Warning("Could not write job {JobId} to the event log ({Reason}); it is in this log only.",
                    r.JobId, ex.Message);
            }
        }
    }

    private static void WriteToEventLog(string message)
    {
        // Not SourceExists first: that enumerates every log, including ones a user may not read.
        // Writing with an unregistered source throws for a standard user, which the caller handles.
        using var log = new EventLog("Application") { Source = ProductIdentity.PrintBridge.EventLogSource };
        log.WriteEntry(message, EventLogEntryType.Error);
    }
}
