using System.Runtime.Versioning;

namespace ScanBridge.Common;

/// <summary>
/// The filesystem locations of one product. <see cref="AppPaths"/> is this class bound to
/// ScanBridge; the reasoning for where each location lives is documented there.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ProductPaths
{
    public ProductPaths(ProductIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), identity.FolderName);
        UserDataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), identity.FolderName);
        LogDirectory = Path.Combine(UserDataDirectory, "logs");
        MachineLogDirectory = Path.Combine(Root, "logs");
        ConfigFile = Path.Combine(UserDataDirectory, "config.json");
        LegacyConfigFile = Path.Combine(Root, "config.json");
        InstallDirectory = Path.Combine(
            Environment.GetEnvironmentVariable("ProgramW6432")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            identity.FolderName);
    }

    public string Root { get; }
    public string UserDataDirectory { get; }
    public string LogDirectory { get; }
    public string MachineLogDirectory { get; }
    public string ConfigFile { get; }
    public string LegacyConfigFile { get; }
    public string InstallDirectory { get; }

    /// <param name="machineWide">True only for the service; see <see cref="AppPaths"/>.</param>
    public void EnsureDirectories(bool machineWide = false)
    {
        // UserDataDirectory explicitly, not just LogDirectory, because the config file sits
        // beside the log folder rather than inside it; creating only the deeper path would
        // break silently the moment they stopped sharing a root.
        Directory.CreateDirectory(UserDataDirectory);
        Directory.CreateDirectory(LogDirectory);

        if (!machineWide) return;
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(MachineLogDirectory);
    }
}
