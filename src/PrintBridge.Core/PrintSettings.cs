namespace PrintBridge.Core;

public enum Duplex { PrinterDefault, OneSided, LongEdge, ShortEdge }

public enum ColorMode { PrinterDefault, Color, Monochrome }

public enum OrientationOverride { AsDocument, Portrait, Landscape }

/// <summary>
/// What the PC applies to a job for one printer. These win over any PrintTicket the server-side
/// application produced; "default" values leave the printer's own behaviour alone.
/// </summary>
/// <param name="PaperSize">A PageMediaSizeName as a string; null means as the document says.</param>
/// <param name="InputBin">The printer's own bin id; null means automatic.</param>
public sealed record PrintSettings(
    int Copies = 1,
    Duplex Duplex = Duplex.PrinterDefault,
    ColorMode Color = ColorMode.PrinterDefault,
    string? PaperSize = null,
    string? InputBin = null,
    OrientationOverride Orientation = OrientationOverride.AsDocument);

/// <summary>The user's PrintBridge settings file: the target printer and per-printer settings.</summary>
public sealed class PrintBridgeConfig
{
    /// <summary>Empty means "the PC's Windows default printer".</summary>
    public string TargetPrinter { get; set; } = "";

    /// <summary>Keyed by printer name; Windows printer names are case-insensitive.</summary>
    public Dictionary<string, PrintSettings> PerPrinter { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool StartWithWindows { get; set; } = true;
}
