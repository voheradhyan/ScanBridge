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
}
