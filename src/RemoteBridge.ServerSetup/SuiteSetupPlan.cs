namespace RemoteBridge.ServerSetup;

/// <summary>
/// Which engine executables the suite server setup runs, in order, with what arguments.
///
/// Pure on purpose: no files, no registry, no process. The setup window and the command line both
/// reduce to three booleans, and this decides what that means, so it can be tested anywhere.
///
/// Uninstall always names both engines. The suite is removed as a whole; the executor skips an
/// engine that is not installed, so naming one that was never installed is harmless.
/// </summary>
public static class SuiteSetupPlan
{
    public const string ScanEngine = "ScanBridge-Server.exe";
    public const string PrintEngine = "PrintBridge-Server.exe";

    public static IReadOnlyList<(string Exe, string Args)> For(bool scan, bool print, bool uninstall)
    {
        var steps = new List<(string Exe, string Args)>();

        if (uninstall)
        {
            steps.Add((ScanEngine, "--uninstall"));
            steps.Add((PrintEngine, "--uninstall"));
            return steps;
        }

        if (scan) steps.Add((ScanEngine, "--install"));
        if (print) steps.Add((PrintEngine, "--install"));
        return steps;
    }
}
