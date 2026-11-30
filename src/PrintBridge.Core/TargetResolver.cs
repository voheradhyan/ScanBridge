namespace PrintBridge.Core;

/// <summary>Decides which installed printer a job goes to.</summary>
public static class TargetResolver
{
    /// <summary>
    /// FellBack is true when a printer was configured but is no longer installed, so the user
    /// can be told their choice was replaced. An empty configuration is a normal "use the default",
    /// not a fall back. Printer is null when there is nothing to print on.
    /// </summary>
    public static (string? Printer, bool FellBack) Resolve(
        string configured, IReadOnlyCollection<string> installed, string? windowsDefault)
    {
        if (!string.IsNullOrEmpty(configured))
        {
            string? match = installed.FirstOrDefault(
                p => string.Equals(p, configured, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return (match, false);
            return (DefaultIfInstalled(installed, windowsDefault), true);
        }

        return (DefaultIfInstalled(installed, windowsDefault), false);
    }

    private static string? DefaultIfInstalled(IReadOnlyCollection<string> installed, string? windowsDefault) =>
        windowsDefault is not null && installed.Contains(windowsDefault, StringComparer.OrdinalIgnoreCase)
            ? windowsDefault
            : null;
}
