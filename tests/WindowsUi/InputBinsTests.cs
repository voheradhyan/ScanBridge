using System.Xml.Linq;
using PrintBridge.Printing;
using Xunit;

namespace RemoteBridge.Tests.WindowsUi;

[Trait("Platform", "Windows")]
public class InputBinsTests
{
    private static FileStream Fixture() =>
        File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "caps-vendor-bins.xml"));

    [Fact]
    public void Parser_lists_standard_and_vendor_bins()
    {
        using var xml = Fixture();
        var bins = InputBins.Parse(xml);
        Assert.Equal(new[] { ("psk:AutoSelect", "AutoSelect"), ("ns0000:Tray3", "Tray 3") }, bins);
    }

    [Fact]
    public void Parser_returns_nothing_when_printer_has_no_bin_feature()
    {
        using var xml = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "caps-simplex-mono.xml"));
        Assert.Empty(InputBins.Parse(xml));
    }

    [Fact]
    public void Fragment_names_the_vendor_bin_with_its_namespace()
    {
        using var xml = Fixture();
        var fragment = InputBins.BuildTicketFragment(xml, "ns0000:Tray3");
        Assert.NotNull(fragment);
        var doc = XDocument.Parse(fragment!); // well-formed
        Assert.Contains("ns0000:Tray3", fragment);
        Assert.Equal("http://schemas.example.invalid/printing/trays",
            doc.Root!.GetNamespaceOfPrefix("ns0000")!.NamespaceName);
    }

    [Fact]
    public void Fragment_is_null_for_unknown_bin()
    {
        using var xml = Fixture();
        Assert.Null(InputBins.BuildTicketFragment(xml, "ns0000:Nope"));
    }
}
