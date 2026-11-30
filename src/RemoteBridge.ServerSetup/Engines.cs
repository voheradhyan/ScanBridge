using System.Reflection;
using System.Runtime.Versioning;
using ScanBridge.Common;

namespace RemoteBridge.ServerSetup;

/// <summary>
/// The two engine executables carried inside this one, and where they are written to run.
///
/// They are run from a private directory, not from where they are installed, for uninstall as well
/// as install. Both engines' uninstall locate their installation from the registry (the Apps and
/// Features entry for ScanBridge, the service's image path for PrintBridge), not from the running
/// file, and PrintBridge's uninstall deliberately leaves its install folder behind when it is run
/// from inside it. Running from a copy elsewhere is therefore what lets it remove the folder.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Engines
{
    private const string Prefix = "RemoteBridge.Engine/";

    public static IEnumerable<string> Names() =>
        Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(n => n[Prefix.Length..]);

    public static void Extract(string name, string destination)
    {
        using Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream(Prefix + name)
            ?? throw new FileNotFoundException(
                $"This build does not carry {name}. Rebuild with installer\\Build-All.ps1.");
        using FileStream target = File.Create(destination);
        source.CopyTo(target);
    }

    /// <summary>
    /// A new directory only SYSTEM and Administrators can enter. Created already protected, in one
    /// call, so there is no moment when it inherits permissions a standard user could write through:
    /// these files are executed elevated. It sits directly under ProgramData, with a random name,
    /// rather than under a shared parent a standard user could have created first.
    /// </summary>
    public static DirectoryInfo CreatePrivateDirectory()
    {
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "RemoteBridge-setup-" + Guid.NewGuid().ToString("N"));

        var directory = new DirectoryInfo(path);
        directory.Create(SecureDirectory.SystemOnlyPolicy());
        return directory;
    }
}
