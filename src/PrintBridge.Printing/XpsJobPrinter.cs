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
    /// <summary>
    /// Cancelling the token completes the returned task at once. The spooler calls (Write,
    /// capabilities, ticket merge) are synchronous and cannot be interrupted, so if a driver hangs
    /// the worker thread is abandoned (it is a background thread) and its late result is ignored.
    /// </summary>
    public static Task<(PrintStatus Status, int Pages, string Message)> PrintAsync(
        Stream xps, string printerName, PrintSettings s, int serverCopies, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult((PrintStatus.Cancelled, 0, "Cancelled"));

        var tcs = new TaskCompletionSource<(PrintStatus, int, string)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ct.Register(() => tcs.TrySetResult((PrintStatus.Cancelled, 0, "Cancelled")));
        _ = tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);

        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(PrintOnThisThread(xps, printerName, s, serverCopies, ct)); }
            catch (OperationCanceledException) { tcs.TrySetResult((PrintStatus.Cancelled, 0, "Cancelled")); }
            catch (Exception ex) { tcs.TrySetResult((PrintStatus.PrinterError, 0, ex.Message)); }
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
            int pages;
            try
            {
                package = Package.Open(source, FileMode.Open, FileAccess.Read);

                // OpenXPS is a different format that XpsDocument cannot open; name it instead of
                // reporting a vague corrupt-file error.
                if (OpenXps.IsOpenXps(
                        package.GetRelationships().Select(r => r.RelationshipType),
                        package.GetParts().Select(p => p.ContentType)))
                {
                    return (PrintStatus.InvalidDocument, 0, OpenXps.UnsupportedMessage);
                }

                PackageStore.AddPackage(packageUri, package);
                registered = true;
                document = new XpsDocument(package, CompressionOption.NotCompressed, packageUri.AbsoluteUri);
                sequence = document.GetFixedDocumentSequence()
                           ?? throw new InvalidDataException("No fixed document sequence.");
                // Reading the page count walks the document, so a corrupt page fails here.
                pages = sequence.DocumentPaginator.PageCount;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (PrintStatus.InvalidDocument, 0, "The document is not a valid XPS file.");
            }

            PrintQueue? queue;
            try { queue = LocalPrinters.Find(printerName); }
            catch (PrintSystemException ex) { return (PrintStatus.PrinterError, 0, ex.Message); }
            if (queue is null)
                return (PrintStatus.PrinterNotFound, 0, $"Printer not found: {printerName}");

            using (queue)
            {
                ct.ThrowIfCancellationRequested();
                var ticket = TicketBuilder.MergeValidated(
                    queue, TicketBuilder.Build(s, queue.GetPrintCapabilities(), serverCopies), s.InputBin);

                var writer = PrintQueue.CreateXpsDocumentWriter(queue);
                writer.Write(sequence, ticket); // Already spooled: do not report Cancelled after this.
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
