namespace PrintBridge.Core;

public sealed record LocalPrinter(string Name, bool IsDefault, bool IsOnline);

public sealed record PrinterOptions(
    IReadOnlyList<Duplex> Duplex,
    bool Color,
    IReadOnlyList<string> PaperSizes,
    IReadOnlyList<(string Id, string Display)> InputBins,
    int MaxCopies);

/// <summary>
/// The PC's installed printers and what each can do. Lives here so Core stays free of
/// System.Printing; the printing layer provides the implementation.
/// </summary>
public interface IPrinterCatalog
{
    IReadOnlyList<LocalPrinter> List();
    PrinterOptions Capabilities(string name);
    string? WindowsDefault();
}
