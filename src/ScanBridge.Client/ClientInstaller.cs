using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;
using PrintBridge.Core;
using ScanBridge.Common;

namespace ScanBridge.Client;

/// <summary>
/// Installs and removes the client half, from inside the executable being installed.
///
/// Per user, and never elevated. That is not a convenience: the add-in registration lives in
/// HKCU, the shared key is protected with the user's own DPAPI key, and the tray application
/// has to run as the person whose scanner it is. An elevated install writes all of that into
/// the administrator's account, where the user it was meant for cannot see any of it — and it
/// fails in the most confusing way possible, by appearing to succeed.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ClientInstaller
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Per user by default: %LocalAppData%\Programs\RemoteBridge.</summary>
    public static string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "RemoteBridge");

    /// <summary>
    /// Where ScanBridge-Client installed itself. An install migrates from here: the old Run key,
    /// shortcuts and Apps &amp; Features entry are removed, and this folder is deleted once the
    /// suite app is in place. ScanBridge's settings and secrets are elsewhere and are not touched.
    /// </summary>
    public static string LegacyDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "ScanBridge");

    /// <summary>Where Windows says this is installed (the suite, or an older ScanBridge-Client), or null if it is not.</summary>
    public static string? InstalledDirectory() =>
        AddRemovePrograms.InstalledLocation(ClientInstallPlan.UninstallKey, machineWide: false)
        ?? AddRemovePrograms.InstalledLocation(ClientInstallPlan.LegacyUninstallKey, machineWide: false);

    /// <summary>
    /// What the setup window shows and calls back into.
    ///
    /// The window collects choices; every rule about how the client installs stays here, where
    /// it is already written down. Note that RequiresElevation is false and stays false: this
    /// half refuses to run elevated at all, so there is nothing for the window to escalate to.
    /// </summary>
    public static Setup.SetupPlan SetupPlan() => new()
    {
        ProductName = "RemoteBridge Suite",
        Summary = "Makes the scanner and printers attached to this PC usable by applications "
                + "running inside your Remote Desktop session.",
        DefaultDirectory = DefaultDirectory,
        OffersStartWithWindows = true,
        RequiresElevation = false,
        ExistingInstall = InstalledDirectory,
        ExistingVersion = () =>
            AddRemovePrograms.InstalledVersion(ClientInstallPlan.UninstallKey, machineWide: false)
            ?? AddRemovePrograms.InstalledVersion(ClientInstallPlan.LegacyUninstallKey, machineWide: false),

        Install = (choices, writer) => Setup.SetupHost.Capturing(writer, () =>
            Install(choices.Directory, startNow: true,
                    desktopShortcut: choices.DesktopShortcut,
                    startWithWindows: choices.StartWithWindows)),

        Uninstall = writer => Setup.SetupHost.Capturing(writer, Uninstall),
    };

    public static int Install(string? installDirectory, bool startNow = true,
                              bool desktopShortcut = true, bool startWithWindows = true)
    {
        if (IsElevated())
        {
            Console.Error.WriteLine("""
                Do not run this as an administrator.

                Everything it installs belongs to one user: the Remote Desktop add-in is
                registered under HKCU, the key it authenticates with is protected by that
                user's own DPAPI key, and the tray application must run as the person whose
                scanner it is. Installed from an elevated prompt, all of that lands in the
                administrator's account and the intended user gets nothing — while the install
                appears to have worked.

                Run it again normally, as the account you use Remote Desktop with.
                """);
            return 5;
        }

        string target = installDirectory ?? DefaultDirectory;

        try
        {
            Console.WriteLine($"Installing RemoteBridge Suite to {target}");

            // Before anything is written. The RDP add-in is loaded inside mstsc.exe whenever a
            // Remote Desktop session is open, and Windows will not replace a loaded image — so
            // an upgrade attempted mid-session used to copy the new program into place and then
            // fail on the add-in, leaving a new executable beside old plugins. That combination
            // is worse than not upgrading at all, and it looked like a successful install right
            // up until scanning quietly stopped working.
            if (BlockedPayload(target) is { } lockedFile)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine(lockedFile);
                Console.Error.WriteLine();
                Console.Error.WriteLine("Nothing was changed.");
                return 6;
            }

            StopRunningCopy();

            Directory.CreateDirectory(target);
            string installedExe = Path.Combine(target, ClientInstallPlan.ProgramFileName);

            // Every rule about what gets installed, registered and migrated is in the plan, where
            // it is tested; this only carries it out.
            var run = new StepRunner(
                RunningDirectory(),
                desktopDescription: "Makes this PC's scanner and printers usable inside a Remote Desktop session");
            foreach (InstallStep step in ClientInstallPlan.ForInstall(new ClientInstallPlan.Options(
                         target, LegacyDirectory, startWithWindows, desktopShortcut,
                         Environment.Is64BitOperatingSystem)))
            {
                run.Execute(step);
            }

            if (PluginRegistration.PolicyBlockReason() is { } blocked)
            {
                Console.WriteLine();
                Console.WriteLine($"  Warning: {blocked}");
            }

            if (LegacyFirewallNote(installedExe) is { } firewall)
            {
                Console.WriteLine();
                Console.WriteLine($"  {firewall}");
            }

            Console.WriteLine();
            Console.WriteLine("Installed. Reconnect your Remote Desktop session — mstsc.exe loads add-ins");
            Console.WriteLine("when it connects, so a session that is already open will not see the scanner or printer.");

            if (startNow) Process.Start(new ProcessStartInfo(installedExe) { UseShellExecute = true });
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
        StopRunningCopy();

        var run = new StepRunner(RunningDirectory(), desktopDescription: string.Empty);
        // Where it was actually installed (a --to or folder-picker install is not in the default folder),
        // provided that folder holds this program: a registry value is not a licence to delete a folder.
        string directory = ClientInstallPlan.UninstallDirectory(InstalledDirectory(), DefaultDirectory,
            d => File.Exists(Path.Combine(d, ClientInstallPlan.ProgramFileName))
                 || File.Exists(Path.Combine(d, "ScanBridge.Client.exe")));
        foreach (InstallStep step in ClientInstallPlan.ForUninstall(directory, LegacyDirectory))
            run.Execute(step);

        Console.WriteLine(run.Problems == 0 ? "\nRemoved." : "\nRemoved, with the problems noted above.");
        return run.Problems == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ pieces

    /// <summary>
    /// A read-only look at the old direct-connection firewall rule. Returns the note to print if the rule
    /// exists and names a different program than the one just installed, else null. Never throws and
    /// never changes anything: a failed or slow check just prints nothing.
    /// </summary>
    private static string? LegacyFirewallNote(string installedExe)
    {
        try
        {
            using var netsh = Process.Start(new ProcessStartInfo("netsh.exe", LegacyFirewallRule.ShowRuleArguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (netsh is null) return null;

            Task<string> output = netsh.StandardOutput.ReadToEndAsync();
            if (!netsh.WaitForExit(5000))
            {
                try { netsh.Kill(); } catch (InvalidOperationException) { }
                return null;
            }

            return LegacyFirewallRule.IsStale(netsh.ExitCode, output.GetAwaiter().GetResult(), installedExe)
                ? LegacyFirewallRule.Note
                : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static bool IsElevated()
        => new WindowsPrincipal(WindowsIdentity.GetCurrent())
            .IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>
    /// Is any file this install would have to replace currently locked by another process?
    /// Returns a message naming it, or null when the install can proceed.
    ///
    /// A file whose contents already match is not a problem: it will be skipped, not rewritten,
    /// so being loaded somewhere is irrelevant. Only a file that genuinely has to change and
    /// cannot counts.
    /// </summary>
    private static string? BlockedPayload(string target)
    {
        var payload = new List<(string Resource, string Path)>();
        foreach (string architecture in new[] { "x64", "x86" })
        {
            foreach (string plugin in new[] { ClientInstallPlan.ScanPluginFile, ClientInstallPlan.PrintPluginFile })
                payload.Add(($"{architecture}/{plugin}", Path.Combine(target, architecture, plugin)));
        }
        payload.Add(($"x86/{ClientInstallPlan.ScanHostFile}", Path.Combine(target, "x86", ClientInstallPlan.ScanHostFile)));

        foreach ((string resource, string path) in payload)
        {
            if (!EmbeddedPayload.Contains(resource) || !File.Exists(path)) continue;
            if (EmbeddedPayload.HashOf(resource) == EmbeddedPayload.HashOfFile(path)) continue;

            try
            {
                // Opened the way the replacement would open it. If this succeeds the file is
                // free and the install can go ahead.
                using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                string holders = FileLock.DescribeHolders(path);
                return $"{Path.GetFileName(path)} has changed in this version and is in use{holders}.";
            }
        }

        return null;
    }

    private static void StopRunningCopy()
    {
        // The suite app, and the ScanBridge-Client it replaces.
        var running = Process.GetProcessesByName("RemoteBridge-Client")
            .Concat(Process.GetProcessesByName("ScanBridge.Client"));

        foreach (Process process in running)
        {
            try
            {
                if (process.Id == Environment.ProcessId) continue;
                process.Kill();
                process.WaitForExit(5000);
                Console.WriteLine("  stopped the copy that was already running");
            }
            catch (Exception)
            {
                // Another user's copy on a shared PC; not ours to stop, and its files are
                // somewhere else.
            }
            finally
            {
                process.Dispose();
            }
        }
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

    /// <summary>The folder this process is running from; it cannot delete itself.</summary>
    private static string RunningDirectory() =>
        Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty) ?? string.Empty;

    /// <summary>
    /// Carries out the plan's steps against the real machine, reporting each. Failures of
    /// the non-essential kind (a shortcut, a folder that is still in use) are reported and counted
    /// rather than thrown, so one of them does not abandon an install that has otherwise worked.
    /// </summary>
    private sealed class StepRunner(string runningDirectory, string desktopDescription)
    {
        public int Problems { get; private set; }

        /// <summary>True once an add-in registration was skipped because its DLL is missing.</summary>
        private bool _addInSkipped;

        public void Execute(InstallStep step)
        {
            switch (step)
            {
                case CopyProgram copy:
                    Directory.CreateDirectory(Path.GetDirectoryName(copy.Destination)!);
                    CopySelf(copy.Destination);
                    break;

                case ExtractPayload extract:
                    Extract(extract);
                    break;

                case RegisterAddIn add:
                    if (!RegisterWithRdpClient(add)) _addInSkipped = true;
                    break;

                case UnregisterAddIn remove:
                    new AddInRegistration(IdentityFor(remove.AddInName)).Unregister();
                    Console.WriteLine($"  unregistered the {remove.AddInName} add-in");
                    break;

                case SetRunKey set:
                {
                    using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
                        ?? throw new InvalidOperationException("Cannot open the Run key.");
                    key.SetValue(set.ValueName, set.Command, RegistryValueKind.String);
                    Console.WriteLine("  starts with Windows");
                    break;
                }

                case RemoveRunKey remove:
                    RemoveRunValue(remove.ValueName);
                    break;

                case CreateStartMenuShortcut link:
                    CreateShortcut(Shortcuts.UserStartMenu(link.Name), link.Target, "start menu  ");
                    break;

                case CreateDesktopShortcut link:
                    CreateShortcut(Shortcuts.UserDesktop(link.Name), link.Target, "desktop     ");
                    break;

                case RemoveShortcuts links:
                    foreach (string file in new[] { Shortcuts.UserStartMenu(links.Name),
                                                    Shortcuts.UserDesktop(links.Name) })
                    {
                        if (Shortcuts.Remove(file)) Console.WriteLine($"  removed {file}");
                    }
                    break;

                case RemoveDesktopShortcut link:
                    // Cleared on a re-install: take the old one away rather than leaving a
                    // shortcut the user has just asked not to have.
                    if (Shortcuts.Remove(Shortcuts.UserDesktop(link.Name)))
                        Console.WriteLine("  removed the desktop shortcut");
                    break;

                case RegisterUninstallEntry entry:
                    AddRemovePrograms.Register(entry.Key, entry.DisplayName, entry.Executable,
                                               entry.Directory, machineWide: false);
                    Console.WriteLine($"  listed in    Apps & Features as {entry.DisplayName} {AddRemovePrograms.Version}");
                    break;

                case RemoveUninstallEntry entry:
                    AddRemovePrograms.Unregister(entry.Key, machineWide: false);
                    break;

                case DeleteDirectory delete:
                    if (delete.OnlyIfAllAddInsRegistered && _addInSkipped)
                        Console.WriteLine($"  keeping {delete.Path}: an add-in could not be registered, so the old copy may still be needed");
                    else DeleteFolder(delete.Path);
                    break;

                default:
                    throw new InvalidOperationException($"Unknown install step {step}.");
            }
        }

        private void Extract(ExtractPayload extract)
        {
            if (!EmbeddedPayload.Contains(extract.Resource))
            {
                Console.WriteLine($"  not carried by this build: {extract.Resource}");
                return;
            }

            string hash = EmbeddedPayload.Extract(extract.Resource, extract.Destination);
            Console.WriteLine($"  payload      {extract.Destination}  [{hash}]");
        }

        /// <summary>
        /// Registers an add-in mstsc.exe loads. Which bitness that is depends on the Remote
        /// Desktop client, not on us; the plan already chose the one matching this OS.
        /// </summary>
        private static bool RegisterWithRdpClient(RegisterAddIn add)
        {
            if (!File.Exists(add.PluginPath))
            {
                Console.Error.WriteLine($"  the {add.AddInName} add-in was not laid down at {add.PluginPath}; not registering it");
                return false;
            }

            var registration = new AddInRegistration(IdentityFor(add.AddInName));
            registration.Register(add.PluginPath);
            Console.WriteLine($"  registered   HKCU\\{registration.KeyPath}");
            return true;
        }

        private static ProductIdentity IdentityFor(string addInName)
        {
            if (addInName == ProductIdentity.ScanBridge.AddInName) return ProductIdentity.ScanBridge;
            if (addInName == ProductIdentity.PrintBridge.AddInName) return ProductIdentity.PrintBridge;
            throw new InvalidOperationException($"Unknown add-in '{addInName}'.");
        }

        private void RemoveRunValue(string name)
        {
            try
            {
                using RegistryKey? run = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                run?.DeleteValue(name, throwOnMissingValue: false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  could not remove the auto-start entry '{name}': {ex.Message}");
                Problems++;
            }
        }

        /// <summary>
        /// A shortcut failing is not worth aborting an install that has otherwise succeeded: the
        /// product works without them, it is just harder to launch.
        /// </summary>
        private void CreateShortcut(string path, string target, string label)
        {
            try
            {
                Shortcuts.Create(path, target, desktopDescription);
                Console.WriteLine($"  {label} {path}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"  could not create the shortcut {path}: {ex.Message}");
            }
        }

        private void DeleteFolder(string directory)
        {
            if (!Directory.Exists(directory)) return;

            // The directory this process is running from cannot delete itself; say so rather
            // than reporting a success that leaves files behind.
            if (string.Equals(Path.GetFullPath(runningDirectory).TrimEnd('\\'),
                              Path.GetFullPath(directory).TrimEnd('\\'),
                              StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {directory} is where this copy is running from; delete it once this exits.");
                return;
            }

            try
            {
                Directory.Delete(directory, recursive: true);
                Console.WriteLine($"  removed {directory}");
            }
            catch (Exception ex)
            {
                // Typically an add-in still loaded by a Remote Desktop session. The new install
                // does not depend on this folder, so it is reported and left for later.
                Console.Error.WriteLine($"  {directory} could not be removed: {ex.Message}");
                Problems++;
            }
        }
    }
}
