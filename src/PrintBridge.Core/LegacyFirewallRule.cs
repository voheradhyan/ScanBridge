namespace PrintBridge.Core;

/// <summary>
/// The ScanBridge direct-connection firewall rule made by <c>ALLOW-DIRECT-CONNECTION.bat</c> is a
/// program-path rule. Migrating the client to the RemoteBridge folder changes the program path, so an
/// existing rule keeps naming the old executable and LAN-fallback scanning stops until an administrator
/// reruns the .bat (review finding I6). The install only reads the rule and says so; it never edits
/// the firewall, which needs administrator rights the client never has.
/// </summary>
public static class LegacyFirewallRule
{
    public const string RuleName = "ScanBridge (direct connection)";

    /// <summary>The read-only query: <c>netsh advfirewall firewall show rule name="..." verbose</c> works for a standard user.</summary>
    public const string ShowRuleArguments = "advfirewall firewall show rule name=\"" + RuleName + "\" verbose";

    public const string Note =
        "Note: the direct-connection firewall rule for ScanBridge still points at the old program location, so " +
        "scanning over the local network without the Remote Desktop channel will not work until you run " +
        "ALLOW-DIRECT-CONNECTION.bat again as an administrator (right-click, Run as administrator). " +
        "Scanning and printing through Remote Desktop are not affected.";

    /// <summary>
    /// True when the rule exists and does not name <paramref name="currentClientPath"/>. Language
    /// independent: it looks for the path in the output rather than for a localised "Program:" label.
    /// </summary>
    /// <param name="netshExitCode">0 when a rule matched; netsh exits 1 and prints "No rules match" otherwise.</param>
    public static bool IsStale(int netshExitCode, string netshOutput, string currentClientPath)
    {
        if (netshExitCode != 0 || string.IsNullOrWhiteSpace(netshOutput)) return false;
        if (netshOutput.IndexOf(RuleName, StringComparison.OrdinalIgnoreCase) < 0) return false;
        return netshOutput.IndexOf(currentClientPath, StringComparison.OrdinalIgnoreCase) < 0;
    }
}
