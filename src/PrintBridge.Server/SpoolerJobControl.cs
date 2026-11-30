using System.Runtime.Versioning;

namespace PrintBridge.Server;

/// <summary>
/// <see cref="ISpoolerJobControl"/> over winspool SetJob. Windows only; not unit-tested.
///
/// With the Local Port route the spooler has usually retired the job by the time delivery finishes
/// (the port got all its bytes), so the status text is rarely seen. The person who printed is told
/// by <see cref="WtsUserNotifier"/> instead; the event log keeps the record. Both calls tolerate a job
/// that is gone.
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
