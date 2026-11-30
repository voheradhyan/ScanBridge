using System.Printing;
using PrintBridge.Core;
using PrintBridge.Printing;
using Xunit;

namespace RemoteBridge.Tests.WindowsUi;

[Trait("Platform", "Windows")]
public class TicketBuilderTests
{
    private static PrintCapabilities Caps(string fixture)
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
        return new PrintCapabilities(stream);
    }

    private static PrintTicket Build(PrintSettings s, string fixture, int serverCopies = 1)
        => Sta.Run(() => TicketBuilder.Build(s, Caps(fixture), serverCopies));

    [Fact]
    public void Copies_multiply_server_copies()
        => Assert.Equal(6, Build(new PrintSettings(Copies: 2), "caps-duplex-color.xml", serverCopies: 3).CopyCount);

    [Fact]
    public void Copies_clamped_to_printer_max()
        => Assert.Equal(5, Build(new PrintSettings(Copies: 3), "caps-simplex-mono.xml", serverCopies: 4).CopyCount);

    [Fact]
    public void Duplex_not_set_when_printer_cannot()
        => Assert.Null(Build(new PrintSettings(Duplex: Duplex.LongEdge), "caps-simplex-mono.xml").Duplexing);

    [Fact]
    public void Duplex_set_when_printer_can()
        => Assert.Equal(Duplexing.TwoSidedLongEdge,
            Build(new PrintSettings(Duplex: Duplex.LongEdge), "caps-duplex-color.xml").Duplexing);

    [Fact]
    public void Color_set_when_supported()
        => Assert.Equal(OutputColor.Color,
            Build(new PrintSettings(Color: ColorMode.Color), "caps-duplex-color.xml").OutputColor);

    [Fact]
    public void AsDocument_leaves_orientation_unset()
        => Assert.Null(Build(new PrintSettings(Orientation: OrientationOverride.AsDocument),
            "caps-duplex-color.xml").PageOrientation);
}
