using System.IO.Packaging;
using System.Printing;
using System.Runtime.Versioning;
using System.Windows.Documents;
using System.Windows.Xps;
using System.Windows.Xps.Packaging;
using PrintBridge.Core;
using ScanBridge.Protocol;

namespace PrintBridge.Printing;

/// <summary>
/// Prints an XPS document to a local printer with the user's settings. XPS needs an STA thread, so
/// the work runs on a dedicated one. Nothing here touches disk: the package is opened straight from
/// the stream. Printer faults come back as a status, never as an exception.
/// </summary>
[SupportedOSPlatform("windows")]
public static class XpsJobPrinter
{
    public static Task<(PrintStatus Status, int Pages, string Message)> PrintAsync(
        Stream xps, string printerName, PrintSettings s, int serverCopies, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<(PrintStatus, int, string)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            try { tcs.SetResult(PrintOnThisThread(xps, printerName, s, serverCopies, ct)); }
            catch (OperationCanceledException) { tcs.SetResult((PrintStatus.Cancelled, 0, "Cancelled")); }
            catch (Exception ex) { tcs.SetResult((PrintStatus.PrinterError, 0, ex.Message)); }
        })
        { IsBackground = true, Name = "PrintBridge XPS print" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static (PrintStatus, int, string) PrintOnThisThread(
        Stream xps, string printerName, PrintSettings s, int serverCopies, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Validate the document first so garbage is reported as such even with no printer around.
        Stream source = xps;
        if (!xps.CanSeek)
        {
            var copy = new MemoryStream();
            xps.CopyTo(copy);
            copy.Position = 0;
            source = copy;
        }

        Package? package = null;
        XpsDocument? document = null;
        // A unique name per job: the package store is process-wide and jobs may overlap.
        var packageUri = new Uri($"memorystream://printbridge-{Guid.NewGuid():N}.xps");
        var registered = false;
        try
        {
            FixedDocumentSequence sequence;
            try
            {
                package = Package.Open(source, FileMode.Open, FileAccess.Read);
                PackageStore.AddPackage(packageUri, package);
                registered = true;
                document = new XpsDocument(package, CompressionOption.NotCompressed, packageUri.AbsoluteUri);
                sequence = document.GetFixedDocumentSequence()
                           ?? throw new InvalidDataException("No fixed document sequence.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (PrintStatus.InvalidDocument, 0, "The document is not a valid XPS file.");
            }

            var pages = sequence.DocumentPaginator.PageCount;

            PrintQueue? queue;
            try { queue = LocalPrinters.Find(printerName); }
            catch (PrintSystemException ex) { return (PrintStatus.PrinterError, 0, ex.Message); }
            if (queue is null)
                return (PrintStatus.PrinterNotFound, 0, $"Printer not found: {printerName}");

            using (queue)
            {
                ct.ThrowIfCancellationRequested();
                var ticket = TicketBuilder.MergeValidated(
                    queue, TicketBuilder.Build(s, queue.GetPrintCapabilities(), serverCopies));

                var writer = PrintQueue.CreateXpsDocumentWriter(queue);
                using (ct.Register(() => { try { writer.CancelAsync(); } catch (Exception) { } }))
                {
                    writer.Write(sequence, ticket);
                }
                ct.ThrowIfCancellationRequested();
            }
            return (PrintStatus.Printed, pages, "Printed");
        }
        catch (Exception ex) when (ex is PrintSystemException or XpsWriterException
                                       or IOException or InvalidOperationException)
        {
            return (PrintStatus.PrinterError, 0, ex.Message);
        }
        finally
        {
            try { document?.Close(); } catch (Exception) { }
            if (registered) PackageStore.RemovePackage(packageUri);
            try { package?.Close(); } catch (Exception) { }
        }
    }
}
