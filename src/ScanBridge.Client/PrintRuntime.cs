using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using PrintBridge.Core;
using PrintBridge.Printing;
using ScanBridge.Common;
using ScanBridge.Protocol;

namespace ScanBridge.Client;

/// <summary>
/// The glue between PrintBridge.Core (which cannot touch System.Printing) and PrintBridge.Printing:
/// the one place that turns "a job arrived" and "print a test page" into a printer, its settings
/// and an XPS print. The tray app and the <c>--print-test-page</c> command both go through here,
/// so a good test page means real jobs will print.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class PrintRuntime
{
    public static string ConfigPath { get; } = new ProductPaths(ProductIdentity.PrintBridge).ConfigFile;

    public static IPrinterCatalog Catalog { get; } = new LocalPrinters();

    /// <summary>Prints one assembled job on the current target with that printer's saved settings.</summary>
    public static async Task<PrintResultMessage> PrintJobAsync(
        PrintJobBeginMessage begin, Stream document, CancellationToken ct)
    {
        // The target and its settings are read per job, so a change saved in the window applies
        // to the next job without restarting anything.
        var (printer, _, settings) = PrintTarget.Resolve(Catalog, ConfigPath);
        if (printer is null)
        {
            return new PrintResultMessage(begin.JobId, PrintStatus.PrinterNotFound, 0,
                "No printer is chosen on the PC and Windows has no default printer.");
        }

        var (status, pages, message) = await XpsJobPrinter
            .PrintAsync(document, printer, settings, Math.Max(1, begin.Copies), ct).ConfigureAwait(false);
        return new PrintResultMessage(begin.JobId, status, pages, message);
    }

    /// <summary>Builds and prints the generated test page; the same XPS path a real job takes.</summary>
    public static async Task<(PrintStatus Status, int Pages, string Message)> PrintTestPageAsync(
        string printer, PrintSettings settings, CancellationToken ct)
    {
        using MemoryStream page = TestPage.Build(printer, settings);
        return await XpsJobPrinter.PrintAsync(page, printer, settings, 1, ct).ConfigureAwait(false);
    }

    /// <summary><c>--print-test-page</c>: 0 when the page was printed, 1 otherwise. One line on stdout.</summary>
    public static int RunTestPageCommand()
    {
        try
        {
            // On a worker thread so nothing here can wait on the dispatcher that is running us.
            return Task.Run(async () =>
            {
                var (printer, fellBack, settings) = PrintTarget.Resolve(Catalog, ConfigPath);
                if (printer is null)
                {
                    Console.WriteLine("FAILED: no printer is chosen and Windows has no default printer.");
                    return 1;
                }

                var (status, pages, message) = await PrintTestPageAsync(
                    printer, settings with { Copies = 1 }, CancellationToken.None).ConfigureAwait(false);

                if (status == PrintStatus.Printed)
                {
                    string note = fellBack ? " (the chosen printer is not installed; used the Windows default)" : "";
                    Console.WriteLine($"Test page sent to {printer}: {pages} page{(pages == 1 ? "" : "s")}.{note}");
                    return 0;
                }

                Console.WriteLine($"FAILED on {printer}: {status}. {message}");
                return 1;
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAILED: {ex.Message}");
            return 1;
        }
    }
}
