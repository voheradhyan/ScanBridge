using System.Printing;
using System.Runtime.Versioning;
using PrintBridge.Core;

namespace PrintBridge.Printing;

/// <summary>The PC's installed printers and what each one can do, read through System.Printing.</summary>
[SupportedOSPlatform("windows")]
public sealed class LocalPrinters : IPrinterCatalog
{
    private static readonly EnumeratedPrintQueueTypes[] QueueTypes =
        { EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections };

    public IReadOnlyList<LocalPrinter> List()
    {
        var result = new List<LocalPrinter>();
        try
        {
            var def = WindowsDefault();
            using var server = new LocalPrintServer();
            foreach (var queue in server.GetPrintQueues(QueueTypes))
            {
                using (queue)
                {
                    result.Add(new LocalPrinter(
                        queue.FullName,
                        def is not null && string.Equals(def, queue.FullName, StringComparison.OrdinalIgnoreCase),
                        !IsOffline(queue)));
                }
            }
        }
        catch (PrintSystemException)
        {
            // The spooler is not answering: report what we have rather than throw into the UI.
        }
        return result;
    }

    public string? WindowsDefault()
    {
        try
        {
            using var queue = LocalPrintServer.GetDefaultPrintQueue();
            return queue.FullName;
        }
        catch (PrintSystemException)
        {
            return null; // No default printer set.
        }
    }

    public PrinterOptions Capabilities(string name)
    {
        try
        {
            using var queue = Find(name);
            return queue is null ? Empty : OptionsFrom(queue.GetPrintCapabilities());
        }
        catch (PrintSystemException)
        {
            return Empty;
        }
    }

    /// <summary>Maps driver capabilities to the options the UI offers. Public so it is testable from XML.</summary>
    public static PrinterOptions OptionsFrom(PrintCapabilities caps)
    {
        var duplex = new List<Duplex>();
        foreach (var d in caps.DuplexingCapability)
        {
            var mapped = d switch
            {
                Duplexing.OneSided => (Duplex?)Duplex.OneSided,
                Duplexing.TwoSidedLongEdge => Duplex.LongEdge,
                Duplexing.TwoSidedShortEdge => Duplex.ShortEdge,
                _ => null,
            };
            if (mapped is { } m) duplex.Add(m);
        }

        var paper = caps.PageMediaSizeCapability
            .Where(p => p.PageMediaSizeName.HasValue)
            .Select(p => p.PageMediaSizeName!.Value.ToString())
            .ToList();

        var bins = caps.InputBinCapability
            .Select(b => (Id: b.ToString(), Display: b.ToString()))
            .ToList();

        return new PrinterOptions(
            duplex,
            caps.OutputColorCapability.Contains(OutputColor.Color),
            paper,
            bins,
            caps.MaxCopyCount is int max && max > 0 ? max : 1);
    }

    /// <summary>Finds a queue by name, case-insensitively; null when there is none. The caller disposes it.</summary>
    internal static PrintQueue? Find(string name)
    {
        using var server = new LocalPrintServer();
        foreach (var queue in server.GetPrintQueues(QueueTypes))
        {
            if (string.Equals(queue.FullName, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(queue.Name, name, StringComparison.OrdinalIgnoreCase))
                return queue;
            queue.Dispose();
        }
        return null;
    }

    private static bool IsOffline(PrintQueue queue)
    {
        try { return queue.IsOffline; }
        catch (PrintSystemException) { return true; }
    }

    private static PrinterOptions Empty { get; } = new(
        Array.Empty<Duplex>(), false, Array.Empty<string>(),
        Array.Empty<(string Id, string Display)>(), 1);
}
