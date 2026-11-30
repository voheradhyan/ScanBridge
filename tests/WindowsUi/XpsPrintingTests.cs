using System.IO.Packaging;
using System.Windows.Xps.Packaging;
using PrintBridge.Core;
using PrintBridge.Printing;
using ScanBridge.Protocol;
using Xunit;

namespace RemoteBridge.Tests.WindowsUi;

[Trait("Platform", "Windows")]
public class XpsPrintingTests
{
    [Fact]
    public void TestPage_is_one_page_xps()
    {
        var pages = Sta.Run(() =>
        {
            using var stream = TestPage.Build("Some Printer", new PrintSettings());
            var uri = new Uri($"memorystream://test-{Guid.NewGuid():N}.xps");
            using var package = Package.Open(stream, FileMode.Open, FileAccess.Read);
            PackageStore.AddPackage(uri, package);
            try
            {
                var doc = new XpsDocument(package, CompressionOption.NotCompressed, uri.AbsoluteUri);
                var count = doc.GetFixedDocumentSequence().DocumentPaginator.PageCount;
                doc.Close();
                return count;
            }
            finally { PackageStore.RemovePackage(uri); }
        });
        Assert.Equal(1, pages);
    }

    [Fact]
    public async Task Print_to_missing_printer_returns_PrinterNotFound()
    {
        using var xps = TestPage.Build("x", new PrintSettings());
        var (status, _, _) = await XpsJobPrinter.PrintAsync(
            xps, "PrintBridge-no-such-printer-" + Guid.NewGuid(), new PrintSettings(), 1, CancellationToken.None);
        Assert.Equal(PrintStatus.PrinterNotFound, status);
    }

    [Fact]
    public async Task Garbage_bytes_return_InvalidDocument()
    {
        using var garbage = new MemoryStream(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        var (status, _, _) = await XpsJobPrinter.PrintAsync(
            garbage, "irrelevant", new PrintSettings(), 1, CancellationToken.None);
        Assert.Equal(PrintStatus.InvalidDocument, status);
    }

    [Fact]
    public async Task Already_cancelled_token_returns_Cancelled_promptly()
    {
        using var xps = TestPage.Build("x", new PrintSettings());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var task = XpsJobPrinter.PrintAsync(xps, "irrelevant", new PrintSettings(), 1, cts.Token);
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(task, done);
        Assert.Equal(PrintStatus.Cancelled, (await task).Status);
    }

    /// <summary>A package shaped like OpenXPS: the OpenXPS start-part relationship and content type.</summary>
    private static MemoryStream OpenXpsPackage()
    {
        var stream = new MemoryStream();
        using (var package = Package.Open(stream, FileMode.Create, FileAccess.ReadWrite))
        {
            var part = package.CreatePart(
                new Uri("/FixedDocumentSequence.fdseq", UriKind.Relative),
                "application/oxps-fixeddocumentsequence+xml");
            using (var w = new StreamWriter(part.GetStream())) w.Write("<FixedDocumentSequence xmlns=\"http://schemas.openxps.org/oxps/v1.0\"/>");
            package.CreateRelationship(part.Uri, TargetMode.Internal,
                "http://schemas.openxps.org/oxps/v1.0/fixedrepresentation");
        }
        stream.Position = 0;
        return stream;
    }

    [Fact]
    public async Task OpenXps_is_reported_as_InvalidDocument_with_a_clear_message()
    {
        using var oxps = OpenXpsPackage();

        var (status, pages, message) = await XpsJobPrinter.PrintAsync(
            oxps, "irrelevant", new PrintSettings(), 1, CancellationToken.None);

        Assert.Equal(PrintStatus.InvalidDocument, status);
        Assert.Equal(0, pages);
        Assert.Equal("The server produced OpenXPS, which this version cannot print", message);
    }

    [Fact]
    public async Task A_normal_xps_is_not_mistaken_for_OpenXps()
    {
        using var xps = TestPage.Build("x", new PrintSettings());

        var (status, _, message) = await XpsJobPrinter.PrintAsync(
            xps, "PrintBridge-no-such-printer-" + Guid.NewGuid(), new PrintSettings(), 1, CancellationToken.None);

        Assert.NotEqual(OpenXps.UnsupportedMessage, message);
        Assert.Equal(PrintStatus.PrinterNotFound, status); // got past the format check
    }
}
