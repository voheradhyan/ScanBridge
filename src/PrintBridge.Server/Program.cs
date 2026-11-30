using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>
/// <c>PrintBridge-Server.exe</c>: one executable, several roles, chosen by the first argument.
///
/// The service and the per-session agent are separate processes (LocalSystem in session 0, the user
/// in their session) but one file, so an installation cannot end up with mismatched halves. The
/// suite setup embeds this file and calls its <c>--install</c> / <c>--uninstall</c>.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("PrintBridge-Server runs on Windows only.");
            return 1;
        }

        return await RunAsync(args).ConfigureAwait(false);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<int> RunAsync(string[] args)
    {
        string role = args.Length > 0 ? args[0].ToLowerInvariant() : string.Empty;

        switch (role)
        {
            case "--session-agent":
                // In the user's session: log to the user's own PrintBridge folder, then, at logon only
                // (the service passes the switch), make PrintBridge the default printer if the server's
                // setting says so, then serve jobs.
                PrintLog.Initialize("printsessionagent");
                if (args.Contains(SessionLauncher.SetDefaultPrinterSwitch, StringComparer.OrdinalIgnoreCase))
                    DefaultPrinter.ApplyForSession();
                return await SessionAgent.SessionAgentMain.RunAsync(args[1..]).ConfigureAwait(false);

            case "--install":
                return ServerInstaller.Install(DirectoryArgument(args));

            case "--uninstall":
                return ServerInstaller.Uninstall();

            case "--help" or "-?" or "/?":
                PrintUsage();
                return 0;
        }

        // No arguments and a console means a person just ran it; the service control manager passes
        // nothing either but gives no console (UserInteractive is false). The setup window belongs to
        // the suite installer, so a person running the engine directly is shown how to use it.
        if (args.Length == 0 && Environment.UserInteractive)
        {
            PrintUsage();
            return 0;
        }

        if (args.Length > 0 && !args.All(a => a.Equals("--console", StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine($"Unknown argument: {args[0]}");
            PrintUsage();
            return 2;
        }

        RunService(args);
        return 0;
    }

    private static string? DirectoryArgument(string[] args)
    {
        int index = Array.FindIndex(args, a => a.Equals("--to", StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void PrintUsage()
    {
        Console.WriteLine($"""
            PrintBridge - server half.

            Print jobs from the printer 'PrintBridge' on this server, delivered to the printer on the
            user's own PC through their Remote Desktop session.

              --install [--to <folder>]   enable XPS Services if needed, create the port and the
                                          printer, install and start the service
                                          (default folder: {ServerInstaller.DefaultInstallDirectory})
              --uninstall                 remove the printer, port, service and job buffer
              --console                   run the service in the foreground, for diagnostics
              --help                      this text

            Installing and removing need administrator rights.
            """);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RunService(string[] args)
    {
        // Running interactively is how the service is debugged on a real server.
        if (args.Contains("--console"))
        {
            var service = new PrintService();
            service.Start(args);

            Console.WriteLine("PrintBridge service running in console mode. Press Ctrl+C to stop.");
            using var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
            stop.Wait();

            service.StopService();
            return;
        }

        System.ServiceProcess.ServiceBase.Run(new PrintService());
    }
}
