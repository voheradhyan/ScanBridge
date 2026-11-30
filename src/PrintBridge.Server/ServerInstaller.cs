using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>
/// Installs and removes the PrintBridge server half from inside the executable being installed.
/// <see cref="ServerInstallPlan"/> decides what happens and in what order; this carries it out.
///
/// Called by the suite setup (<c>PrintBridge-Server.exe --install</c>) and usable on its own.
/// It touches only things named PrintBridge: its own service, printer, port, event source,
/// registry key and folders. It never reads or removes anything of ScanBridge.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ServerInstaller
{
    private static readonly ProductPaths Paths = new(ProductIdentity.PrintBridge);

    private const string DisplayName = "PrintBridge Redirection";
    private const string Description =
        "Sends print jobs from the PrintBridge printer to the printer on the user's own PC, over Remote Desktop.";

    public static IReadOnlyList<InstallStep> Plan(InstallOptions o) => ServerInstallPlan.ForInstall(o);

    public static IReadOnlyList<InstallStep> UninstallPlan(InstallOptions o) => ServerInstallPlan.ForUninstall(o);

    public static string DefaultInstallDirectory => Paths.InstallDirectory;

    public static string BufferDirectory => Path.Combine(Paths.Root, "spool");

    /// <summary>Where the PrintBridge service's executable actually is, if the service exists (it may have been installed with --to).</summary>
    private static string? InstalledDirectory()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{ServerInstallPlan.ServiceName}");
            string? image = key?.GetValue("ImagePath") as string;
            if (string.IsNullOrWhiteSpace(image)) return null;
            string exe = image.Trim().Trim('"');
            return Path.GetFileName(exe).Equals(ServerInstallPlan.ProgramFileName, StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(exe)   // normalised by the plan; only the exe and an empty folder are ever removed
                : null;   // not ours: leave whatever it is alone
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static int Install(string? installDirectory)
    {
        if (!IsElevated())
        {
            Console.Error.WriteLine(
                "This has to run as an administrator: it creates a printer and port and installs a Windows\n" +
                "service. Right-click it and choose 'Run as administrator'.");
            return 5;
        }

        string target = ServerInstallPlan.NormalizeInstallDirectory(installDirectory ?? DefaultInstallDirectory);

        try
        {
            Console.WriteLine($"Installing PrintBridge to {target}");

            StopServiceAndAgents();

            var options = new InstallOptions(target, Paths.Root, BufferDirectory, XpsFeatureEnabled: IsXpsFeatureEnabled());
            foreach (InstallStep step in Plan(options))
            {
                Execute(step);
            }

            StartService();

            Console.WriteLine();
            Console.WriteLine("Installed. Print to the printer 'PrintBridge' from an application in a Remote");
            Console.WriteLine("Desktop session; the page comes out on the printer chosen in the PC's tray app.");
            Console.WriteLine();
            Console.WriteLine("Sign out and back in before testing: the service starts a session agent at");
            Console.WriteLine("logon, and without one there is nothing to hand the job to.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"Install failed: {ex.Message}");
            return 1;
        }
    }

    public static int Uninstall()
    {
        if (!IsElevated())
        {
            // Apps & Features runs this executable as the signed-in user, and it has no elevation
            // manifest (the session agent is this same file), so ask Windows to elevate it here.
            return RelaunchUninstallElevated();
        }

        int problems = 0;
        var options = new InstallOptions(InstalledDirectory() ?? DefaultInstallDirectory, Paths.Root, BufferDirectory,
                                         XpsFeatureEnabled: true);

        foreach (InstallStep step in UninstallPlan(options))
        {
            if (step is RemoveUninstallEntry && problems > 0)
            {
                Console.WriteLine("  left         the Apps & Features entry, so the uninstall can be run again");
                continue;
            }

            try
            {
                Execute(step);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  could not remove {step.Target}: {ex.Message}");
                problems++;
            }
        }

        Console.WriteLine(problems == 0
            ? "\nRemoved. The PrintBridge logs under ProgramData\\PrintBridge\\logs were left for diagnosis."
            : "\nRemoved, with the problems noted above.");

        return problems == 0 ? 0 : 1;
    }

    private static int RelaunchUninstallElevated()
    {
        string? self = Environment.ProcessPath;
        if (self is null)
        {
            Console.Error.WriteLine("This has to run as an administrator. Right-click it and choose 'Run as administrator'.");
            return 5;
        }

        try
        {
            using Process? elevated = Process.Start(new ProcessStartInfo(self, "--uninstall") { UseShellExecute = true, Verb = "runas" });
            if (elevated is null) return 5;
            elevated.WaitForExit();
            return elevated.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The consent prompt was declined.
            Console.Error.WriteLine("Uninstalling needs administrator rights and they were not given. Nothing was removed.");
            return 5;
        }
    }

    // ------------------------------------------------------------------ steps

    private static void Execute(InstallStep step)
    {
        switch (step)
        {
            case EnableXpsFeature f:
                EnableXps(f.FeatureName);
                break;

            case EnsureProtectedDirectory d:
                bool replaced = ProtectedFolder.EnsureForInstall(d.Path, out string? setAside);
                Console.WriteLine(replaced
                    ? $"  secured      {d.Path} (replaced a folder that was not ours)"
                    : $"  secured      {d.Path}");
                if (setAside is not null)
                    Console.WriteLine($"  set aside    {setAside}  (owned by someone else; inspect it, then delete it yourself)");
                break;

            case RegisterUninstallEntry r:
                AddRemovePrograms.Register(r.Key, r.DisplayName, r.ExecutablePath, r.InstallDirectory, machineWide: true);
                Console.WriteLine($"  listed in    Apps & Features as {r.DisplayName} {AddRemovePrograms.Version}");
                break;

            case RemoveUninstallEntry r:
                AddRemovePrograms.Unregister(r.Key, machineWide: true);
                Console.WriteLine("  removed the Apps & Features entry");
                break;

            case AddSpoolPort p:
                Winspool.EnsureLocalPort(p.PortName);
                Console.WriteLine($"  port         {p.PortName}");
                break;

            case AddPrinter p:
                CreatePrinter(p);
                Console.WriteLine($"  printer      {p.PrinterName}  ({p.DriverName}, {(p.Shared ? "shared" : "not shared")})");
                break;

            case InstallService s:
                InstallServiceFiles(s);
                break;

            case RegisterEventSource e:
                RegisterEventLogSource(e.Source);
                break;

            case EnsureDword d:
                EnsureDwordValue(d);
                break;

            case RemoveSetting r:
                Registry.LocalMachine.DeleteSubKeyTree(r.KeyPath, throwOnMissingSubKey: false);
                Console.WriteLine($"  removed      {r.Target}");
                break;

            case RemoveEventSource e:
                if (EventLog.SourceExists(e.Source)) EventLog.DeleteEventSource(e.Source);
                Console.WriteLine($"  removed      event source {e.Source}");
                break;

            case RemoveService s:
                StopServiceAndAgents();
                Console.WriteLine($"  removed      service {s.ServiceName}");
                break;

            case RemovePrinter p:
                RunPowerShell(
                    $"Remove-Printer -Name '{p.PrinterName}' -ErrorAction SilentlyContinue; exit 0");
                Console.WriteLine($"  removed      printer {p.PrinterName}");
                break;

            case RemovePort p:
                try
                {
                    Winspool.DeleteLocalPort(p.PortName);
                    Console.WriteLine($"  removed      port {p.PortName}");
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is 1722 or 1062 or 1058)
                {
                    // RPC server unavailable / service not active / service disabled: the Print Spooler
                    // is stopped or disabled, so there is no port to delete through it. Uninstall goes on.
                    Console.WriteLine($"  skipped      port {p.PortName} (spooler not running)");
                }
                break;

            case RemoveDirectory d:
                RemoveFolder(d.Path);
                break;

            case RemoveFile f:
                if (File.Exists(f.Path))
                {
                    try { File.Delete(f.Path); Console.WriteLine($"  removed      {f.Path}"); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Running from it (this very process): nothing else to do, the folder step then keeps it.
                        Console.WriteLine($"  left         {f.Path} ({ex.Message})");
                    }
                }
                break;

            case RemoveDirectoryIfEmpty d:
                if (Directory.Exists(d.Path) && !Directory.EnumerateFileSystemEntries(d.Path).Any())
                {
                    Directory.Delete(d.Path);
                    Console.WriteLine($"  removed      {d.Path}");
                }
                else if (Directory.Exists(d.Path))
                {
                    Console.WriteLine($"  left         {d.Path} (not empty)");
                }
                break;

            default:
                throw new InvalidOperationException($"Unknown install step {step.GetType().Name}.");
        }
    }

    private static bool IsElevated()
        => new WindowsPrincipal(WindowsIdentity.GetCurrent())
            .IsInRole(WindowsBuiltInRole.Administrator);

    private static bool IsXpsFeatureEnabled()
    {
        // The state is the enum's name, so this does not depend on the display language.
        (int exit, string output, _) = RunPowerShellCapture(
            $"(Get-WindowsOptionalFeature -Online -FeatureName {ServerInstallPlan.XpsFeatureName}).State");
        return exit == 0 && output.Trim().Equals("Enabled", StringComparison.OrdinalIgnoreCase);
    }

    private static void EnableXps(string feature)
    {
        Console.WriteLine($"  feature      enabling {feature} (this can take a minute)");
        (int exit, string output, string error) = RunPowerShellCapture(
            $"Enable-WindowsOptionalFeature -Online -FeatureName {feature} -All -NoRestart | Out-Null");

        if (exit != 0 || !IsXpsFeatureEnabled())
        {
            string detail = (error.Length > 0 ? error : output).Trim();
            throw new InvalidOperationException(
                $"The Windows feature XPS Services ({feature}) is not installed and could not be enabled. " +
                "PrintBridge's printer needs its 'Microsoft XPS Document Writer v4' driver. Enable it " +
                $"yourself (Enable-WindowsOptionalFeature -Online -FeatureName {feature}), restart if " +
                "Windows asks, then run the installer again." + (detail.Length > 0 ? $" Windows said: {detail}" : ""));
        }

        Console.WriteLine($"  feature      {feature} enabled");
    }

    private static void CreatePrinter(AddPrinter p)
    {
        // Replaced, not reused: a printer left over from an earlier install may name another port or
        // driver, and a half-matching printer is worse than none. Names are constants, never input.
        string share = p.Shared ? $" -Shared -ShareName '{ServerInstallPlan.ShareName}'" : "";
        (int exit, string output, string error) = RunPowerShellCapture(
            "$ErrorActionPreference = 'Stop'; " +
            $"if (Get-Printer -Name '{p.PrinterName}' -ErrorAction SilentlyContinue) {{ Remove-Printer -Name '{p.PrinterName}' }}; " +
            $"Add-Printer -Name '{p.PrinterName}' -DriverName '{p.DriverName}' -PortName '{p.PortName}'{share}");

        if (exit != 0)
        {
            string detail = (error.Length > 0 ? error : output).Trim();
            throw new InvalidOperationException(
                $"Could not create the printer '{p.PrinterName}' on '{p.DriverName}'. " +
                "Check that the Print Spooler service is running and the XPS Services feature is enabled. " +
                $"Windows said: {detail}");
        }
    }

    private static void InstallServiceFiles(InstallService s)
    {
        Directory.CreateDirectory(s.InstallDirectory);

        // Before a byte is written into it: LocalSystem runs from here and the launcher starts it as
        // every signed-in user, so its permissions are a privilege boundary.
        SecureDirectory.HardenForService(s.InstallDirectory);
        Console.WriteLine("  secured      " + s.InstallDirectory);

        CopySelf(s.ExecutablePath);

        // LocalSystem is required: WTSQueryUserToken and CreateProcessAsUser need SeTcbPrivilege to
        // launch the per-session agent. Depends on the spooler, whose port this service serves.
        RunChecked("sc.exe", $"create {s.ServiceName} binPath= \"\\\"{s.ExecutablePath}\\\"\" start= auto " +
                             $"obj= LocalSystem DisplayName= \"{DisplayName}\" depend= Spooler", "create the service");
        RunChecked("sc.exe", $"description {s.ServiceName} \"{Description}\"", "set the service description");
        RunChecked("sc.exe", $"failure {s.ServiceName} reset= 86400 actions= restart/5000/restart/10000/restart/30000",
                   "set the service recovery actions");
        Console.WriteLine($"  service      {s.ServiceName}");
    }

    private static void RegisterEventLogSource(string source)
    {
        // Registered here, by the elevated installer, because the session agent runs as the user and
        // cannot create one; it writes failed-job entries to this source if it exists.
        try
        {
            if (!EventLog.SourceExists(source))
                EventLog.CreateEventSource(source, "Application");
            Console.WriteLine($"  event log    source {source}");
        }
        catch (Exception ex)
        {
            // Not fatal: the file log is the one read in practice.
            Console.Error.WriteLine($"  event log source not registered: {ex.Message}");
        }
    }

    private static void EnsureDwordValue(EnsureDword d)
    {
        using RegistryKey key = Registry.LocalMachine.CreateSubKey(d.KeyPath);
        if (key.GetValue(d.ValueName) is null)
            key.SetValue(d.ValueName, d.DefaultValue, RegistryValueKind.DWord);
        Console.WriteLine($"  setting      {d.Target} = {key.GetValue(d.ValueName)}");
    }

    private static void RemoveFolder(string path)
    {
        if (!Directory.Exists(path)) return;

        string? self = Environment.ProcessPath;
        if (self is not null && self.StartsWith(Path.GetFullPath(path) + Path.DirectorySeparatorChar,
                                                StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"  left         {path} (this program is running from it; delete it afterwards)");
            return;
        }

        Directory.Delete(path, recursive: true);
        Console.WriteLine($"  removed      {path}");
    }

    private static void StartService()
    {
        using var service = new ServiceController(ServerInstallPlan.ServiceName);
        service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        Console.WriteLine("  service started");
    }

    private static void StopServiceAndAgents()
    {
        using (var existing = ServiceController.GetServices()
                   .FirstOrDefault(s => s.ServiceName == ServerInstallPlan.ServiceName))
        {
            if (existing is not null)
            {
                try
                {
                    if (existing.Status != ServiceControllerStatus.Stopped)
                    {
                        existing.Stop();
                        existing.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"  could not stop the running service: {ex.Message}");
                }

                // sc delete is asynchronous: the service stays "marked for deletion" until every handle closes.
                int exit = Run("sc.exe", $"delete {ServerInstallPlan.ServiceName}");
                if (exit != 0 && exit != ErrorServiceMarkedForDelete)
                    throw new InvalidOperationException($"sc delete failed (exit code {exit}).");
                WaitUntilServiceGone();
            }
        }

        // Session agents outlive the service: they run in users' sessions. One left behind would keep
        // serving a pipe the next service never feeds. Matched by this product's own image name only,
        // and never this process (the two roles share one executable).
        foreach (int pid in LeftoverAgentPids())
        {
            try
            {
                using Process agent = Process.GetProcessById(pid);
                agent.Kill();
                agent.WaitForExit(5000);
                Console.WriteLine($"  stopped a leftover session agent (pid {pid})");
            }
            catch (Exception)
            {
                // Gone already, or another user's session. The service replaces it when that user reconnects.
            }
        }
    }

    private const int ErrorServiceMarkedForDelete = 1072;
    private const int ErrorServiceDoesNotExist = 1060;

    /// <summary>Polls until the service no longer exists, instead of guessing how long Windows takes.</summary>
    private static void WaitUntilServiceGone()
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (Run("sc.exe", $"query {ServerInstallPlan.ServiceName}") == ErrorServiceDoesNotExist) return;
            Thread.Sleep(500);
        }

        throw new InvalidOperationException(
            "The PrintBridge service is still marked for deletion. Close the Services console and Event " +
            "Viewer (anything that has it open), then run this again.");
    }

    /// <summary>
    /// Session agents by command line, not image name alone: the service and an install run are the same
    /// executable. This process is never included.
    /// </summary>
    private static IEnumerable<int> LeftoverAgentPids()
    {
        (int exit, string output, _) = RunPowerShellCapture(
            "Get-CimInstance Win32_Process -Filter \"Name='" + ServerInstallPlan.ProgramFileName + "'\" | " +
            "Where-Object { $_.CommandLine -like '*--session-agent*' } | ForEach-Object { $_.ProcessId }");
        if (exit != 0) yield break;

        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(line, out int pid) && pid != Environment.ProcessId) yield return pid;
    }

    private static void CopySelf(string destination)
    {
        string source = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine this executable's path.");

        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination),
                          StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("  already running from the install directory; not copying over itself");
            return;
        }

        File.Copy(source, destination, overwrite: true);
        Console.WriteLine($"  program      {destination}");
    }

    private static void RunChecked(string program, string arguments, string what)
    {
        int exit = Run(program, arguments);
        if (exit != 0) throw new InvalidOperationException($"Could not {what} ({program} exit code {exit}).");
    }

    private static int Run(string program, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException($"Could not run {program}.");

        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    private static void RunPowerShell(string script) => RunPowerShellCapture(script);

    private static (int Exit, string Output, string Error) RunPowerShellCapture(string script)
    {
        using var process = Process.Start(new ProcessStartInfo("powershell.exe")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Could not run powershell.exe.");

        // Both pipes are drained so a chatty cmdlet cannot fill one and stall.
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error.GetAwaiter().GetResult());
    }
}
