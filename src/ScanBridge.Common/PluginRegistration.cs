using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ScanBridge.Common;

/// <summary>
/// Registers the DVC plugin with the Remote Desktop client.
///
/// mstsc.exe discovers add-ins at connect time from
/// HKCU\Software\Microsoft\Terminal Server Client\Default\AddIns\&lt;name&gt;, where the "Name"
/// value is the full path to a DLL exporting VirtualChannelGetInstance. This lives under
/// HKCU, so registration needs no elevation and is per-user — which is correct, since the
/// agent and its scanners are per-user too.
/// </summary>
[SupportedOSPlatform("windows")]
public static class PluginRegistration
{
    private static readonly AddInRegistration Registration = new(ProductIdentity.ScanBridge);
    private const string PolicyPath = @"Software\Policies\Microsoft\Windows NT\Terminal Services\Client";

    public static string KeyPath => Registration.KeyPath;

    public static void Register(string pluginDllPath) => Registration.Register(pluginDllPath);

    public static void Unregister() => Registration.Unregister();

    public static bool IsRegistered() => Registration.IsRegistered();

    public static string? RegisteredPath() => Registration.RegisteredPath();

    /// <summary>
    /// Checks the group policy that can stop mstsc.exe loading add-ins at all.
    ///
    /// This is the single most common cause of "everything is installed and nothing happens":
    /// the plugin never gets loaded, so the server sees no channel and reports no scanner.
    /// Returns null when policy permits us, or a description of what is blocking.
    /// </summary>
    public static string? PolicyBlockReason()
    {
        using RegistryKey? machine = Registry.LocalMachine.OpenSubKey(PolicyPath);
        using RegistryKey? user = Registry.CurrentUser.OpenSubKey(PolicyPath);

        var policies = new List<IReadOnlyDictionary<string, object?>>();
        foreach (RegistryKey? key in new[] { machine, user })
        {
            if (key is null) continue;
            policies.Add(new Dictionary<string, object?>
            {
                ["DisableAddIns"] = key.GetValue("DisableAddIns"),
                ["AllowedAddIns"] = key.GetValue("AllowedAddIns"),
            });
        }

        return PolicyBlockReason(policies, new[]
        {
            ProductIdentity.ScanBridge.AddInName,
            ProductIdentity.PrintBridge.AddInName,
        });
    }

    /// <summary>
    /// The policy decision on already-read values (one dictionary per policy hive), so it can be
    /// tested without a registry. Every add-in in <paramref name="addIns"/> must be on an
    /// allow-list if one exists; each one that is not is named. Entries are matched exactly
    /// (case-insensitive), never as a substring, so "MyScanBridge" does not allow "ScanBridge".
    /// </summary>
    public static string? PolicyBlockReason(
        IEnumerable<IReadOnlyDictionary<string, object?>> policies, IReadOnlyCollection<string> addIns)
    {
        foreach (var policy in policies)
        {
            if (policy.TryGetValue("DisableAddIns", out object? disabled) && disabled is int d && d != 0)
                return @"Group policy 'DisableAddIns' is set under " + PolicyPath +
                       ". The Remote Desktop client will not load any add-in until it is cleared.";

            if (policy.TryGetValue("AllowedAddIns", out object? list) && list is string allowed && allowed.Length > 0)
            {
                var entries = allowed.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var missing = addIns
                    .Where(a => !entries.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList();

                if (missing.Count > 0)
                {
                    return "Group policy 'AllowedAddIns' is an allow-list that does not include " +
                           string.Join(" or ", missing.Select(m => $"'{m}'")) +
                           ". Add " + (missing.Count == 1 ? "it" : "them") + ", or the add-in will not load.";
                }
            }
        }

        return null;
    }
}
