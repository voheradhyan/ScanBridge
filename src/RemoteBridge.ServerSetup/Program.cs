using System.Runtime.Versioning;
using ScanBridge.Setup;

namespace RemoteBridge.ServerSetup;

/// <summary>
/// <c>RemoteBridge-Server.exe</c>: the server half of the suite in one file. Double-click for the
/// setup window with Scanning and Printing checkboxes (both on); or from a command prompt:
/// <c>--install [--scan] [--print]</c>, <c>--uninstall</c>, <c>--help</c>.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("RemoteBridge-Server runs on Windows only.");
            return 1;
        }

        return Run(args);
    }

    [SupportedOSPlatform("windows")]
    private static int Run(string[] args)
    {
        string role = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;

        switch (role)
        {
            case "--install":
            {
                bool scan = Has(args, "--scan");
                bool print = Has(args, "--print");
                // Neither named means both: the plain "--install" is the whole suite.
                if (!scan && !print) scan = print = true;
                return SuiteInstaller.Run(scan, print, uninstall: false);
            }

            case "--uninstall":
                return SuiteInstaller.Run(scan: true, print: true, uninstall: true);

            case "--extract":
                return Extract(args.Length > 1 ? args[1] : null);

            case "--help" or "-?" or "/?":
                PrintUsage();
                return 0;
        }

        if (args.Length == 0)
            return SetupHost.Run(BuildPlan());

        Console.Error.WriteLine($"Unknown argument: {args[0]}");
        PrintUsage();
        return 2;
    }

    [SupportedOSPlatform("windows")]
    // Internal so the screenshot tests render exactly this plan.
    internal static SetupPlan BuildPlan() => new()
    {
        ProductName = "RemoteBridge Server",
        Summary = "Scanner and printer redirection for Remote Desktop sessions on this server. " +
                  "Choose what to install.",
        DefaultDirectory = string.Empty,
        ChoosesFolder = false,
        OffersDesktopShortcut = false,
        OffersComponents = true,
        RequiresElevation = false,   // the manifest already demands administrator rights
        ExistingInstall = SuiteInstaller.ExistingInstall,
        ExistingVersion = SuiteInstaller.ExistingVersion,
        Install = (choices, writer) => SetupHost.Capturing(writer,
            () => SuiteInstaller.Run(choices.Scanning, choices.Printing, uninstall: false)),
        Uninstall = writer => SetupHost.Capturing(writer,
            () => SuiteInstaller.Run(scan: true, print: true, uninstall: true)),
    };

    private static bool Has(string[] args, string name) =>
        args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Writes the carried engines to a folder, installing nothing. The build uses it to prove both
    /// are really inside; a build that missed one looks identical from outside.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static int Extract(string? directory)
    {
        if (directory is null)
        {
            Console.Error.WriteLine("Usage: --extract <folder>");
            return 2;
        }

        string[] names = Engines.Names().ToArray();
        if (names.Length == 0)
        {
            Console.Error.WriteLine("This executable carries no engines. Rebuild with installer\\Build-All.ps1.");
            return 3;
        }

        Directory.CreateDirectory(directory);
        foreach (string name in names)
        {
            string destination = Path.Combine(directory, name);
            Engines.Extract(name, destination);
            Console.WriteLine($"{name,-28} {new FileInfo(destination).Length,11:N0} bytes");
        }

        return 0;
    }

    private static void PrintUsage() => Console.WriteLine("""
        RemoteBridge Suite - server half.

        Scanners and printers attached to a user's own PC, usable by applications running in their
        Remote Desktop session on this server.

          --install [--scan] [--print]   install scanning, printing, or (with neither switch) both
          --uninstall                    remove both
          --extract <folder>             write out the two carried engines, installing nothing
          --help                         this text

        With no arguments a setup window opens. Installing and removing need administrator rights.
        """);
}
