using System.Runtime.Versioning;

namespace PrintBridge.Server;

/// <summary>
/// <see cref="ISpoolerJobControl"/> over winspool SetJob. Windows only; not unit-tested.
///
/// Caveat for the owner's spike: with the pipe route the spooler may already have retired the job
/// by the time delivery finishes (the port got all its bytes), in which case the status text is
/// never seen and the event-log entry is the only record. Both calls tolerate a job that is gone.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SpoolerJobControl : ISpoolerJobControl
{
    public const string PrinterName = "PrintBridge";

    public void Fail(uint jobId, string statusText)
    {
        IntPtr printer = Winspool.Open(PrinterName, Winspool.PRINTER_ACCESS_ADMINISTER);
        try { Winspool.SetStatusAndDelete(printer, jobId, statusText); }
        finally { Winspool.Close(printer); }
    }

    public void Complete(uint jobId)
    {
        IntPtr printer = Winspool.Open(PrinterName, Winspool.PRINTER_ACCESS_ADMINISTER);
        try { Winspool.Delete(printer, jobId); }
        finally { Winspool.Close(printer); }
    }
}
