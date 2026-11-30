namespace PrintBridge.Core;

/// <summary>One thing the PC installer does. The plan is data; <c>ClientInstaller</c> carries it out.</summary>
public abstract record InstallStep;

/// <summary>Write a file carried inside the executable (silently skipped by the installer when this build does not carry it).</summary>
public sealed record ExtractPayload(string Resource, string Destination) : InstallStep;

public sealed record CopyProgram(string Destination) : InstallStep;

/// <summary>Register a DVC add-in under HKCU ...\Terminal Server Client\Default\AddIns\&lt;AddInName&gt;.</summary>
public sealed record RegisterAddIn(string AddInName, string PluginPath) : InstallStep;

public sealed record UnregisterAddIn(string AddInName) : InstallStep;

public sealed record SetRunKey(string ValueName, string Command) : InstallStep;

public sealed record RemoveRunKey(string ValueName) : InstallStep;

public sealed record CreateStartMenuShortcut(string Name, string Target) : InstallStep;

public sealed record CreateDesktopShortcut(string Name, string Target) : InstallStep;

/// <summary>Removes the Start menu and the desktop shortcut of that name.</summary>
public sealed record RemoveShortcuts(string Name) : InstallStep;

/// <summary>Removes only the desktop one: a re-install where the user cleared that option.</summary>
public sealed record RemoveDesktopShortcut(string Name) : InstallStep;

public sealed record RegisterUninstallEntry(string Key, string DisplayName, string Executable, string Directory) : InstallStep;

public sealed record RemoveUninstallEntry(string Key) : InstallStep;

/// <summary>
/// Delete an installed program folder. Never a settings or secrets location.
/// <paramref name="OnlyIfAllAddInsRegistered"/> is for the legacy folder: the runner skips it when
/// any add-in registration was skipped (its DLL missing), so a registration is never left
/// pointing into a deleted folder.
/// </summary>
public sealed record DeleteDirectory(string Path, bool OnlyIfAllAddInsRegistered = false) : InstallStep;

/// <summary>
/// The suite PC app's install and uninstall, as an ordered list of steps computed from the
/// choices alone, so every rule (what is registered, what a migration removes, what an uninstall
/// leaves alone) is testable without touching the registry or the disk.
///
/// The legacy values are what the old ScanBridge-Client installer used; they are removed on
/// install so an upgrade leaves one tray entry, not two. ScanBridge's and PrintBridge's settings
/// and secrets live under their own unchanged AppData and HKCU keys, which no step here names.
/// </summary>
public static class ClientInstallPlan
{
    public const string ProgramFileName = "RemoteBridge-Client.exe";
    public const string RunValueName = "RemoteBridge";
    public const string ShortcutName = "RemoteBridge Suite";
    public const string UninstallKey = "RemoteBridge";
    public const string DisplayName = "RemoteBridge Suite";

    public const string ScanAddInName = "ScanBridge";
    public const string PrintAddInName = "PrintBridge";
    public const string ScanPluginFile = "ScanBridge.DvcPlugin.dll";
    public const string PrintPluginFile = "PrintBridge.DvcPlugin.dll";
    public const string ScanHostFile = "ScanBridge.ScanHost.exe";

    // What ScanBridge-Client registered. Taken from the old ClientInstaller.
    public const string LegacyRunValueName = "ScanBridge";
    public const string LegacyShortcutName = "ScanBridge";
    public const string LegacyUninstallKey = "ScanBridge";

    /// <param name="InstallDirectory">Where the suite app goes.</param>
    /// <param name="LegacyInstallDirectory">The old ScanBridge-Client folder, removed when it differs from <paramref name="InstallDirectory"/>.</param>
    /// <param name="Is64BitOs">Picks which add-in bitness is registered: mstsc.exe matches the OS.</param>
    public sealed record Options(
        string InstallDirectory,
        string? LegacyInstallDirectory,
        bool StartWithWindows = true,
        bool DesktopShortcut = true,
        bool Is64BitOs = true);

    public static IReadOnlyList<InstallStep> ForInstall(Options o)
    {
        string exe = Path.Combine(o.InstallDirectory, ProgramFileName);
        string arch = o.Is64BitOs ? "x64" : "x86";
        var steps = new List<InstallStep> { new CopyProgram(exe) };

        // Both bitnesses of both add-ins are laid down; only the OS-matching ones are registered.
        foreach (string a in new[] { "x64", "x86" })
        {
            steps.Add(new ExtractPayload($"{a}/{ScanPluginFile}", Path.Combine(o.InstallDirectory, a, ScanPluginFile)));
            steps.Add(new ExtractPayload($"{a}/{PrintPluginFile}", Path.Combine(o.InstallDirectory, a, PrintPluginFile)));
        }
        steps.Add(new ExtractPayload($"x86/{ScanHostFile}", Path.Combine(o.InstallDirectory, "x86", ScanHostFile)));

        steps.Add(new RegisterAddIn(ScanAddInName, Path.Combine(o.InstallDirectory, arch, ScanPluginFile)));
        steps.Add(new RegisterAddIn(PrintAddInName, Path.Combine(o.InstallDirectory, arch, PrintPluginFile)));

        steps.Add(o.StartWithWindows ? new SetRunKey(RunValueName, $"\"{exe}\"") : new RemoveRunKey(RunValueName));
        steps.Add(new CreateStartMenuShortcut(ShortcutName, exe));
        steps.Add(o.DesktopShortcut ? new CreateDesktopShortcut(ShortcutName, exe) : new RemoveDesktopShortcut(ShortcutName));

        steps.Add(new RegisterUninstallEntry(UninstallKey, DisplayName, exe, o.InstallDirectory));

        // Migration from ScanBridge-Client: one tray entry afterwards, not two.
        steps.Add(new RemoveRunKey(LegacyRunValueName));
        steps.Add(new RemoveShortcuts(LegacyShortcutName));
        steps.Add(new RemoveUninstallEntry(LegacyUninstallKey));
        if (!string.IsNullOrEmpty(o.LegacyInstallDirectory) && !SameDirectory(o.LegacyInstallDirectory, o.InstallDirectory))
            steps.Add(new DeleteDirectory(o.LegacyInstallDirectory, OnlyIfAllAddInsRegistered: true));

        return steps;
    }

    /// <summary>
    /// The folder an uninstall should remove: where Windows says the client is installed (a <c>--to</c> or
    /// folder-picker install lives elsewhere than the default), but only if that folder really holds this
    /// program. A registry value that points at some other folder is never deleted from; the default is used.
    /// </summary>
    /// <param name="registered">The InstallLocation from the Apps &amp; Features entry, or null.</param>
    /// <param name="holdsOurProgram">True if the folder contains the client executable (current or legacy name).</param>
    public static string UninstallDirectory(string? registered, string defaultDirectory, Func<string, bool> holdsOurProgram) =>
        !string.IsNullOrWhiteSpace(registered) && holdsOurProgram(registered) ? registered : defaultDirectory;

    /// <summary>Removes both add-ins, the Run key, the shortcuts and the program folder. User settings and secrets are not named.</summary>
    public static IReadOnlyList<InstallStep> ForUninstall(string installDirectory, string? legacyInstallDirectory)
    {
        var steps = new List<InstallStep>
        {
            new UnregisterAddIn(ScanAddInName),
            new UnregisterAddIn(PrintAddInName),
            new RemoveRunKey(RunValueName),
            new RemoveRunKey(LegacyRunValueName),
            new RemoveShortcuts(ShortcutName),
            new RemoveShortcuts(LegacyShortcutName),
            new RemoveUninstallEntry(UninstallKey),
            new RemoveUninstallEntry(LegacyUninstallKey),
            new DeleteDirectory(installDirectory),
        };
        if (!string.IsNullOrEmpty(legacyInstallDirectory) && !SameDirectory(legacyInstallDirectory, installDirectory))
            steps.Add(new DeleteDirectory(legacyInstallDirectory));
        return steps;
    }

    private static bool SameDirectory(string a, string b) =>
        string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
}
