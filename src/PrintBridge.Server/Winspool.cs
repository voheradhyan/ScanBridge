using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PrintBridge.Server;

/// <summary>
/// The few winspool.drv calls the server needs, kept apart so the rest of the pipeline stays
/// testable without a spooler. Windows only; not unit-tested.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Winspool
{
    public const uint JOB_STATUS_PRINTING = 0x00000010;
    public const uint JOB_CONTROL_DELETE = 5;
    public const uint PRINTER_ACCESS_USE = 0x00000008;
    public const uint PRINTER_ACCESS_ADMINISTER = 0x00000004;
    public const uint DM_COPIES = 0x00000100;

    private const int ErrorInsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOB_INFO_2
    {
        public uint JobId;
        public IntPtr pPrinterName;
        public IntPtr pMachineName;
        public IntPtr pUserName;
        public IntPtr pDocument;
        public IntPtr pNotifyName;
        public IntPtr pDatatype;
        public IntPtr pPrintProcessor;
        public IntPtr pParameters;
        public IntPtr pDriverName;
        public IntPtr pDevMode;
        public IntPtr pStatus;
        public IntPtr pSecurityDescriptor;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint StartTime;
        public uint UntilTime;
        public uint TotalPages;
        public uint Size;
        public SYSTEMTIME Submitted;
        public uint Time;
        public uint PagesPrinted;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOB_INFO_1
    {
        public uint JobId;
        public IntPtr pPrinterName;
        public IntPtr pMachineName;
        public IntPtr pUserName;
        public IntPtr pDocument;
        public IntPtr pDatatype;
        public IntPtr pStatus;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint TotalPages;
        public uint PagesPrinted;
        public SYSTEMTIME Submitted;
    }

    /// <summary>What the pipeline needs from a JOB_INFO_2, with the strings already copied out.</summary>
    public sealed record JobSnapshot(uint JobId, string UserName, string Document, uint Status, int Copies, string MachineName);

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, ref PRINTER_DEFAULTS pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", EntryPoint = "EnumJobsW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumJobs(IntPtr hPrinter, uint firstJob, uint noJobs, uint level,
        IntPtr pJob, uint cbBuf, out uint pcbNeeded, out uint pcReturned);

    [DllImport("winspool.drv", EntryPoint = "GetJobW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetJob(IntPtr hPrinter, uint jobId, uint level, IntPtr pJob, uint cbBuf, out uint pcbNeeded);

    [DllImport("winspool.drv", EntryPoint = "SetJobW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetJob(IntPtr hPrinter, uint jobId, uint level, IntPtr pJob, uint command);

    [StructLayout(LayoutKind.Sequential)]
    private struct PRINTER_DEFAULTS
    {
        public IntPtr pDatatype;
        public IntPtr pDevMode;
        public uint DesiredAccess;
    }

    /// <summary>Opens a printer; the caller closes it with <see cref="Close"/>.</summary>
    public static IntPtr Open(string printerName, uint access)
    {
        var defaults = new PRINTER_DEFAULTS { DesiredAccess = access };
        if (!OpenPrinter(printerName, out IntPtr handle, ref defaults))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"OpenPrinter({printerName})");
        return handle;
    }

    public static void Close(IntPtr handle) => ClosePrinter(handle);

    /// <summary>
    /// All jobs currently queued on the printer (JOB_INFO_2).
    ///
    /// The size query and the read are two calls and the queue can grow between them, so the read
    /// is retried on ERROR_INSUFFICIENT_BUFFER. Any other failure throws: "no jobs" must only ever
    /// mean the spooler said there are none.
    /// </summary>
    public static List<JobSnapshot> EnumJobsLevel2(IntPtr printer)
    {
        bool ok = EnumJobs(printer, 0, uint.MaxValue, 2, IntPtr.Zero, 0, out uint needed, out uint returned);
        if (ok) return new List<JobSnapshot>(); // succeeded with a zero-size buffer: nothing queued
        int firstError = Marshal.GetLastWin32Error();
        if (firstError != ErrorInsufficientBuffer) throw new Win32Exception(firstError, "EnumJobs (size query)");

        for (int attempt = 0; attempt < 8; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal((int)Math.Max(needed, 1));
            try
            {
                if (EnumJobs(printer, 0, uint.MaxValue, 2, buffer, needed, out uint nowNeeded, out returned))
                    return Parse(buffer, returned);

                int error = Marshal.GetLastWin32Error();
                if (error != ErrorInsufficientBuffer) throw new Win32Exception(error, "EnumJobs");
                needed = Math.Max(nowNeeded, needed + 1);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        throw new InvalidOperationException("EnumJobs: the queue kept growing; gave up after 8 attempts");
    }

    private static List<JobSnapshot> Parse(IntPtr buffer, uint returned)
    {
        var jobs = new List<JobSnapshot>((int)returned);
        int stride = Marshal.SizeOf<JOB_INFO_2>();
        for (int i = 0; i < returned; i++)
        {
            var info = Marshal.PtrToStructure<JOB_INFO_2>(buffer + i * stride);
            jobs.Add(new JobSnapshot(
                info.JobId,
                Marshal.PtrToStringUni(info.pUserName) ?? "",
                Marshal.PtrToStringUni(info.pDocument) ?? "",
                info.Status,
                ReadCopies(info.pDevMode),
                Marshal.PtrToStringUni(info.pMachineName) ?? ""));
        }

        return jobs;
    }


    /// <summary>
    /// dmCopies out of a DEVMODEW without declaring the whole structure: it sits at byte 86
    /// (32 WCHAR name, four WORDs, dmFields, then five WORDs of the print union) and is valid
    /// only when the DM_COPIES bit of dmFields (byte 72) is set.
    /// </summary>
    private static int ReadCopies(IntPtr devMode)
    {
        if (devMode == IntPtr.Zero) return 1;

        uint fields = (uint)Marshal.ReadInt32(devMode, 72);
        if ((fields & DM_COPIES) == 0) return 1;

        int copies = Marshal.ReadInt16(devMode, 86);
        return copies < 1 ? 1 : copies;
    }

    /// <summary>Sets the job's pStatus text (level 1) and then deletes the job.</summary>
    public static void SetStatusAndDelete(IntPtr printer, uint jobId, string statusText)
    {
        GetJob(printer, jobId, 1, IntPtr.Zero, 0, out uint needed);
        if (needed != 0)
        {
            IntPtr buffer = Marshal.AllocHGlobal((int)needed);
            IntPtr text = Marshal.StringToHGlobalUni(statusText);
            try
            {
                if (GetJob(printer, jobId, 1, buffer, needed, out _))
                {
                    var info = Marshal.PtrToStructure<JOB_INFO_1>(buffer);
                    info.pStatus = text;
                    Marshal.StructureToPtr(info, buffer, fDeleteOld: false);
                    // Best effort: the text is a courtesy, deleting the job is not.
                    SetJob(printer, jobId, 1, buffer, 0);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(text);
                Marshal.FreeHGlobal(buffer);
            }
        }

        Delete(printer, jobId);
    }

    public static void Delete(IntPtr printer, uint jobId)
    {
        if (!SetJob(printer, jobId, 0, IntPtr.Zero, JOB_CONTROL_DELETE))
        {
            int error = Marshal.GetLastWin32Error();
            // 87 (invalid parameter) is what a job the spooler already retired looks like.
            if (error != 87) throw new Win32Exception(error, $"SetJob(delete {jobId})");
        }
    }

    private const uint SERVER_ACCESS_ADMINISTER = 0x00000001;
    private const int ErrorAlreadyExists = 183;
    private const int ErrorUnknownPort = 1796;

    [DllImport("winspool.drv", EntryPoint = "XcvDataW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool XcvData(IntPtr hXcv, string pszDataName, byte[] pInputData, uint cbInputData,
        IntPtr pOutputData, uint cbOutputData, out uint pcbOutputNeeded, out uint pdwStatus);

    /// <summary>
    /// Creates a Local Port through the local port monitor's Xcv interface, the documented way to add
    /// a port programmatically (what the Add Printer wizard does). A port that already exists is not an error.
    /// </summary>
    public static void AddLocalPort(string portName) => XcvPort("AddPort", portName, ErrorAlreadyExists);

    [DllImport("winspool.drv", EntryPoint = "EnumPortsW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumPorts(string? pName, uint level, IntPtr pPorts, uint cbBuf, out uint pcbNeeded, out uint pcReturned);

    /// <summary>True if a port of this name exists (EnumPorts level 1: PORT_INFO_1 is one name pointer).</summary>
    public static bool PortExists(string portName)
    {
        EnumPorts(null, 1, IntPtr.Zero, 0, out uint needed, out _);
        if (needed == 0) return false;

        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!EnumPorts(null, 1, buffer, needed, out _, out uint returned))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "EnumPorts");

            for (int i = 0; i < returned; i++)
            {
                string? name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * IntPtr.Size));
                if (string.Equals(name, portName, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Makes sure the Local Port exists. Presence is checked with EnumPorts rather than inferred from an
    /// error code: skip if present, and if AddPort fails, a port that is nonetheless present is success.
    /// </summary>
    public static void EnsureLocalPort(string portName)
    {
        if (PortExists(portName)) return;

        try
        {
            AddLocalPort(portName);
        }
        catch (Win32Exception) when (PortExists(portName))
        {
            // Created by a concurrent run, or an error code we did not anticipate for "already there".
        }
    }

    /// <summary>Removes a Local Port. A port that is already gone is not an error; one still used by a printer is.</summary>
    public static void DeleteLocalPort(string portName) => XcvPort("DeletePort", portName, ErrorUnknownPort);

    private static void XcvPort(string command, string portName, int tolerated)
    {
        IntPtr xcv = Open(",XcvMonitor Local Port", SERVER_ACCESS_ADMINISTER);
        try
        {
            // The port name as a NUL-terminated UTF-16 string.
            byte[] input = System.Text.Encoding.Unicode.GetBytes(portName + "\0");
            if (!XcvData(xcv, command, input, (uint)input.Length, IntPtr.Zero, 0, out _, out uint status))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"XcvData({command})");

            if (status != 0 && status != tolerated)
                throw new Win32Exception((int)status, $"XcvData({command} {portName})");
        }
        finally
        {
            Close(xcv);
        }
    }
}
