using ScanBridge.Protocol;

namespace PrintBridge.Core;

/// <summary>
/// Which printer a job goes to right now, resolved from the settings file and the printers that
/// are installed at this moment. Read from disk each time so a change saved in the window takes
/// effect on the next job without any notification plumbing, and so the one-shot
/// <c>--print-test-page</c> command (a separate process) sees the same answer as the tray app.
/// </summary>
public static class PrintTarget
{
    /// <summary>
    /// Printer is null when there is nothing to print on (no choice, no usable Windows default).
    /// Settings are that printer's saved ones, or the defaults when it has none.
    /// </summary>
    public static (string? Printer, bool FellBack, PrintSettings Settings) Resolve(
        IPrinterCatalog catalog, string configPath)
    {
        PrintBridgeConfig config = SettingsStore.Load(configPath);
        IReadOnlyList<LocalPrinter> installed = catalog.List();

        var (printer, fellBack) = TargetResolver.Resolve(
            config.TargetPrinter, installed.Select(p => p.Name).ToList(), catalog.WindowsDefault());

        return (printer, fellBack, printer is null ? new PrintSettings() : SettingsStore.For(config, printer));
    }

    /// <summary>What goes to the server in PRINT_TARGET_INFO.</summary>
    public static PrintTargetInfoMessage Info(IPrinterCatalog catalog, string configPath)
    {
        try
        {
            string? printer = Resolve(catalog, configPath).Printer;
            if (printer is null) return new PrintTargetInfoMessage(string.Empty, false);

            bool online = catalog.List().FirstOrDefault(
                p => string.Equals(p.Name, printer, StringComparison.OrdinalIgnoreCase))?.IsOnline ?? false;
            return new PrintTargetInfoMessage(printer, online);
        }
        catch (Exception)
        {
            // The spooler not answering must not stop the link coming up.
            return new PrintTargetInfoMessage(string.Empty, false);
        }
    }
}
