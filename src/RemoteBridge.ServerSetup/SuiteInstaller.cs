using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;
using ScanBridge.Common;
using ScanBridge.Setup;

namespace RemoteBridge.ServerSetup;

/// <summary>Runs the engines the plan names, one after another, and reports what they print.</summary>
[SupportedOSPlatform("windows")]
internal static class SuiteInstaller
{
    private const string ScanUninstallKey = "ScanBridge Server";

    /// <summary>Services each engine registers; their presence is what "installed" means here.</summary>
    private static readonly Dictionary<string, string> ServiceOf = new(StringComparer.OrdinalIgnoreCase)
    {
        [SuiteSetupPlan.ScanEngine] = "ScanBridge",
        [SuiteSetupPlan.PrintEngine] = "PrintBridge",
    };

    public static int Run(bool scan, bool print, bool uninstall)
    {
        IReadOnlyList<(string Exe, string Args)> steps = SuiteSetupPlan.For(scan, print, uninstall);
        if (steps.Count == 0)
        {
            Console.Error.WriteLine("Nothing to do: choose scanning, printing or both.");
            return 2;
        }

        if (!IsElevated())
        {
            Console.Error.WriteLine("This has to run as an administrator. Right-click it and choose " +
                                    "'Run as administrator'.");
            return 5;
        }

        DirectoryInfo? work = null;
        int result = 0;

        try
        {
            work = Engines.CreatePrivateDirectory();

            foreach ((string exe, string args) in steps)
            {
                if (uninstall && !IsInstalled(exe))
                {
                    Console.WriteLine($"{exe}: not installed, nothing to remove.");
                    continue;
                }

                Console.WriteLine($"==> {exe} {args}");
                string path = Path.Combine(work.FullName, exe);
                Engines.Extract(exe, path);

                int code = RunEngine(path, args);
                Console.WriteLine(code == 0 ? "    done" : $"    failed (code {code})");
                if (code != 0 && result == 0) result = code;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        finally
        {
            // The copies are executables that were run elevated; leave none behind.
            if (work is not null)
            {
                try { work.Delete(recursive: true); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Could not delete {work.FullName}: {ex.Message}");
                }
            }
        }

        return result;
    }

    public static string? ExistingInstall()
    {
        string? scan = AddRemovePrograms.InstalledLocation(ScanUninstallKey, machineWide: true);
        if (scan is not null) return scan;

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\PrintBridge");
            string? image = (key?.GetValue("ImagePath") as string)?.Trim().Trim('"');
            return string.IsNullOrEmpty(image) ? null : Path.GetDirectoryName(image);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static string? ExistingVersion() =>
        AddRemovePrograms.InstalledVersion(ScanUninstallKey, machineWide: true);

    private static bool IsInstalled(string exe)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{ServiceOf[exe]}");
            return key is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static int RunEngine(string path, string args)
    {
        var info = new ProcessStartInfo(path, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException($"Could not start {Path.GetFileName(path)}.");

        // Forwarded line by line to whatever the console currently is, which the setup window
        // points at itself while an install runs.
        var gate = new object();
        void Forward(string? line, bool error)
        {
            if (line is null) return;
            lock (gate) (error ? Console.Error : Console.Out).WriteLine("    " + line);
        }

        process.OutputDataReceived += (_, e) => Forward(e.Data, false);
        process.ErrorDataReceived += (_, e) => Forward(e.Data, true);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        return process.ExitCode;
    }

    private static bool IsElevated() =>
        new System.Security.Principal.WindowsPrincipal(
            System.Security.Principal.WindowsIdentity.GetCurrent())
        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
}
