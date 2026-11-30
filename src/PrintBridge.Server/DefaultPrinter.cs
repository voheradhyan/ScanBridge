using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>
/// Makes PrintBridge the signed-in user's default printer, when the server's setting says so.
/// Runs in the session agent at start, as the user: the default printer is a per-user setting,
/// which the service in session 0 could not set for anyone.
/// </summary>
[SupportedOSPlatform("windows")]
public static class DefaultPrinter
{
    /// <summary>The setting's absence means on: that is the documented default.</summary>
    public static bool IsEnabled(object? settingValue) => settingValue is not int value || value == 1;

    public static void ApplyForSession()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(ServerInstallPlan.SettingsKey);
            if (!IsEnabled(key?.GetValue(ServerInstallPlan.SetDefaultPrinterValue)))
            {
                PrintLog.Logger.Information("SetDefaultPrinter is off; leaving the user's default printer alone.");
                return;
            }

            if (SetDefaultPrinter(ServerInstallPlan.PrinterName))
                PrintLog.Logger.Information("PrintBridge is now this user's default printer.");
            else
                PrintLog.Logger.Warning("Could not make PrintBridge the default printer (Win32 error {Error}).",
                    Marshal.GetLastWin32Error());
        }
        catch (Exception ex)
        {
            // Never a reason to stop the agent: printing works without it being the default.
            PrintLog.Logger.Warning(ex, "Could not apply the SetDefaultPrinter setting.");
        }
    }

    [DllImport("winspool.drv", EntryPoint = "SetDefaultPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDefaultPrinter(string name);
}
