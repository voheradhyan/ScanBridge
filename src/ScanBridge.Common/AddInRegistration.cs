using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ScanBridge.Common;

/// <summary>
/// Registers one product's DVC plugin with the Remote Desktop client.
/// <see cref="PluginRegistration"/> is this class bound to ScanBridge and documents how
/// mstsc.exe discovers add-ins.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AddInRegistration
{
    internal const string AddInsPath = @"Software\Microsoft\Terminal Server Client\Default\AddIns";

    private readonly ProductIdentity _identity;

    public AddInRegistration(ProductIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        _identity = identity;
    }

    public string KeyPath => $@"{AddInsPath}\{_identity.AddInName}";

    public void Register(string pluginDllPath)
    {
        if (!File.Exists(pluginDllPath))
            throw new FileNotFoundException("The DVC plugin DLL was not found.", pluginDllPath);

        using RegistryKey key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true)
            ?? throw new InvalidOperationException($"Cannot create HKCU\\{KeyPath}.");

        key.SetValue("Name", pluginDllPath, RegistryValueKind.String);
        Log.Logger.Information("Registered the RDP add-in: {Path}", pluginDllPath);
    }

    public void Unregister()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Logger.Warning(ex, "Could not remove the RDP add-in registration.");
        }
    }

    public bool IsRegistered() => RegisteredPath() is { } path && File.Exists(path);

    public string? RegisteredPath()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue("Name") as string;
    }
}
