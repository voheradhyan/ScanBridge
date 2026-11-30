using System.IO.Packaging;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Xps.Packaging;
using PrintBridge.Core;

namespace PrintBridge.Printing;

/// <summary>
/// A one-page XPS that shows the printer and the settings in effect. It goes through the same
/// <see cref="XpsJobPrinter"/> path as a real job, so a good test page means real jobs will work.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TestPage
{
    private const double PageWidth = 816, PageHeight = 1056; // Letter at 96 dpi.

    public static MemoryStream Build(string printerName, PrintSettings s)
    {
        byte[]? bytes = null;
        Exception? failure = null;
        // WPF elements want an STA thread; build on our own so any caller thread works.
        var thread = new Thread(() =>
        {
            try { bytes = BuildOnThisThread(printerName, s); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("Could not build the test page.", failure);
        return new MemoryStream(bytes!);
    }

    private static byte[] BuildOnThisThread(string printerName, PrintSettings s)
    {
        var page = new FixedPage { Width = PageWidth, Height = PageHeight, Background = Brushes.White };
        var lines = new (string Text, double Size, bool Bold)[]
        {
            ("PrintBridge test page", 28, true),
            ($"Printer: {printerName}", 16, false),
            ("Settings in effect", 18, true),
            ($"Copies: {s.Copies}", 14, false),
            ($"Duplex: {s.Duplex}", 14, false),
            ($"Colour: {s.Color}", 14, false),
            ($"Paper size: {s.PaperSize ?? "as the document says"}", 14, false),
            ($"Input bin: {s.InputBin ?? "automatic"}", 14, false),
            ($"Orientation: {s.Orientation}", 14, false),
            ($"Printed: {DateTime.Now:yyyy-MM-dd HH:mm:ss}", 14, false),
        };
        double top = 72;
        foreach (var (text, size, bold) in lines)
        {
            var block = new TextBlock
            {
                Text = text,
                FontSize = size,
                FontFamily = new FontFamily("Segoe UI"),
                FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
                Foreground = Brushes.Black,
            };
            FixedPage.SetLeft(block, 72);
            FixedPage.SetTop(block, top);
            page.Children.Add(block);
            top += size * 1.8;
        }

        var size2 = new Size(PageWidth, PageHeight);
        page.Measure(size2);
        page.Arrange(new Rect(size2));
        page.UpdateLayout();

        var content = new PageContent();
        ((IAddChild)content).AddChild(page);
        var fixedDocument = new FixedDocument();
        fixedDocument.DocumentPaginator.PageSize = size2;
        fixedDocument.Pages.Add(content);

        var buffer = new MemoryStream();
        var packageUri = new Uri($"memorystream://printbridge-testpage-{Guid.NewGuid():N}.xps");
        var package = Package.Open(buffer, FileMode.Create, FileAccess.ReadWrite);
        PackageStore.AddPackage(packageUri, package);
        try
        {
            var xps = new XpsDocument(package, CompressionOption.Maximum, packageUri.AbsoluteUri);
            XpsDocument.CreateXpsDocumentWriter(xps).Write(fixedDocument);
            xps.Close();
        }
        finally
        {
            PackageStore.RemovePackage(packageUri);
            package.Close();
        }
        // Closing the package may close the stream; ToArray still works on a closed MemoryStream.
        return buffer.ToArray();
    }
}
