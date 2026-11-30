namespace PrintBridge.Server;

/// <summary>One thing the server installer does. The plan is data; <see cref="ServerInstaller"/> carries it out.</summary>
public abstract record InstallStep
{
    /// <summary>The one thing this step acts on (a feature, port, printer, service, source, key or folder). Never empty.</summary>
    public abstract string Target { get; }
}

/// <summary>
/// Makes <paramref name="Path"/> a real folder with a protected SYSTEM + Administrators DACL owned by
/// Administrators, replacing a junction or a folder a standard user created first (review finding C2).
/// Runs before anything is written under the data folder.
/// </summary>
public sealed record EnsureProtectedDirectory(string Path) : InstallStep
{
    public override string Target => Path;
}

/// <summary>Turns on the XPS Services Windows feature, which carries the in-box XPS v4 driver. Fails the install if it cannot.</summary>
public sealed record EnableXpsFeature(string FeatureName) : InstallStep
{
    public override string Target => FeatureName;
}

/// <summary>Creates a Local Port named <paramref name="PortName"/> (the spool pipe) through the local monitor's XcvData "AddPort".</summary>
public sealed record AddSpoolPort(string PortName) : InstallStep
{
    public override string Target => PortName;
}

public sealed record AddPrinter(string PrinterName, string DriverName, string PortName, bool Shared) : InstallStep
{
    public override string Target => PrinterName;
}

/// <summary>Copies this executable to <paramref name="ExecutablePath"/>, registers the service (LocalSystem, automatic) and starts it.</summary>
public sealed record InstallService(string ServiceName, string ExecutablePath, string InstallDirectory) : InstallStep
{
    public override string Target => ServiceName;
}

public sealed record RegisterEventSource(string Source) : InstallStep
{
    public override string Target => Source;
}

/// <summary>Writes a DWORD under HKLM, unless the administrator has already set it (a re-install keeps their choice).</summary>
public sealed record EnsureDword(string KeyPath, string ValueName, int DefaultValue) : InstallStep
{
    public override string Target => $@"HKLM\{KeyPath}\{ValueName}";
}

public sealed record RemoveSetting(string KeyPath) : InstallStep
{
    public override string Target => $@"HKLM\{KeyPath}";
}

public sealed record RemoveEventSource(string Source) : InstallStep
{
    public override string Target => Source;
}

/// <summary>Stops the service and any session agent it started, then deletes it.</summary>
public sealed record RemoveService(string ServiceName) : InstallStep
{
    public override string Target => ServiceName;
}

public sealed record RemovePrinter(string PrinterName) : InstallStep
{
    public override string Target => PrinterName;
}

public sealed record RemovePort(string PortName) : InstallStep
{
    public override string Target => PortName;
}

/// <summary>Deletes a folder this product created (the job buffer). The log folder is never one of these: logs are evidence.</summary>
public sealed record RemoveDirectory(string Path) : InstallStep
{
    public override string Target => Path;
}

/// <summary>Deletes one file the installer itself laid down. Never a folder's contents by pattern.</summary>
public sealed record RemoveFile(string Path) : InstallStep
{
    public override string Target => Path;
}

/// <summary>
/// Lists the server in Settings > Apps > Installed apps (HKLM Uninstall key <paramref name="Key"/>), with an
/// uninstall command that runs this executable's own <c>--uninstall</c>. Without it a Printing-only server
/// cannot be found or removed there (review finding I5).
/// </summary>
public sealed record RegisterUninstallEntry(string Key, string DisplayName, string ExecutablePath, string InstallDirectory) : InstallStep
{
    public override string Target => Key;
}

public sealed record RemoveUninstallEntry(string Key) : InstallStep
{
    public override string Target => Key;
}

/// <summary>Removes a folder only if nothing else is in it, so a shared or mis-chosen folder is never emptied.</summary>
public sealed record RemoveDirectoryIfEmpty(string Path) : InstallStep
{
    public override string Target => Path;
}

/// <param name="InstallDirectory">Where the service executable is installed.</param>
/// <param name="DataDirectory">%ProgramData%\PrintBridge: holds the job buffer and the service log; always protected.</param>
/// <param name="BufferDirectory">The job buffer folder.</param>
/// <param name="XpsFeatureEnabled">Whether the XPS Services feature is already on; the enable step is skipped if so.</param>
/// <param name="SetDefaultPrinter">The default for the per-server "make PrintBridge each user's default printer" setting.</param>
public sealed record InstallOptions(
    string InstallDirectory,
    string DataDirectory,
    string BufferDirectory,
    bool XpsFeatureEnabled,
    bool SetDefaultPrinter = true);

/// <summary>
/// The server install and uninstall as ordered steps computed from the options alone, so the order
/// and the exact names are testable without a spooler. Everything here is named PrintBridge; no step
/// ever names another product, because an uninstall that could reach one is the failure to prevent.
/// </summary>
public static class ServerInstallPlan
{
    public const string ServiceName = "PrintBridge";
    public const string PrinterName = "PrintBridge";
    /// <summary>Only used if a printer is ever created shared. It is not: RDS sessions see local printers without sharing, and a share opens a network path (ruling R15).</summary>
    public const string ShareName = "PrintBridge";
    public const string DriverName = "Microsoft XPS Document Writer v4";
    public const string ProgramFileName = "PrintBridge-Server.exe";

    /// <summary>The XPS Services feature, which holds the in-box XPS v4 driver (named for Windows Server's optional-feature set).</summary>
    public const string XpsFeatureName = "Printing-XPSServices-Features";

    /// <summary>The Local Port: the spooler writes each job into this pipe, which the service serves.</summary>
    public const string PortName = @"\\.\pipe\" + SpoolCapture.PipeName;

    public const string SettingsKey = @"SOFTWARE\PrintBridge";
    public const string SetDefaultPrinterValue = "SetDefaultPrinter";

    public const string EventSource = "PrintBridge";

    /// <summary>The Apps &amp; Features entry's registry key and display name (the key's own name is the text shown).</summary>
    public const string UninstallKey = "PrintBridge Server";

    public const string InstallFolderName = "PrintBridge";

    public static string ExecutablePath(string installDirectory) => Path.Combine(installDirectory, ProgramFileName);

    /// <summary>
    /// The install folder is always one this product owns: a folder whose leaf is PrintBridge. A chosen
    /// folder with another name gets PrintBridge appended, so installing (which secures the folder) and
    /// uninstalling (which removes what it laid down) can never act on someone else's directory.
    /// </summary>
    public static string NormalizeInstallDirectory(string chosen)
    {
        // Both separators are recognised so the rule is the same wherever it is evaluated; the product is Windows-only.
        string trimmed = chosen.TrimEnd('\\', '/');
        string leaf = trimmed[(trimmed.LastIndexOfAny(new[] { '\\', '/' }) + 1)..];
        return string.Equals(leaf, InstallFolderName, StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "\\" + InstallFolderName;
    }

    public static IReadOnlyList<InstallStep> ForInstall(InstallOptions o)
    {
        o = o with { InstallDirectory = NormalizeInstallDirectory(o.InstallDirectory) };
        var steps = new List<InstallStep>();

        // First: nothing may be written under the data folder before it is ours (parent, then children).
        steps.Add(new EnsureProtectedDirectory(o.DataDirectory));
        steps.Add(new EnsureProtectedDirectory(o.BufferDirectory));
        steps.Add(new EnsureProtectedDirectory(Path.Combine(o.DataDirectory, "logs")));

        if (!o.XpsFeatureEnabled) steps.Add(new EnableXpsFeature(XpsFeatureName));
        steps.Add(new AddSpoolPort(PortName));
        steps.Add(new AddPrinter(PrinterName, DriverName, PortName, Shared: false));
        steps.Add(new InstallService(ServiceName, ExecutablePath(o.InstallDirectory), o.InstallDirectory));
        steps.Add(new RegisterEventSource(EventSource));
        steps.Add(new EnsureDword(SettingsKey, SetDefaultPrinterValue, o.SetDefaultPrinter ? 1 : 0));
        steps.Add(new RegisterUninstallEntry(UninstallKey, UninstallKey, ExecutablePath(o.InstallDirectory), o.InstallDirectory));
        return steps;
    }

    /// <summary>
    /// Reverses the install, last thing first. The XPS Services feature stays on: other software
    /// may use it, and removing a Windows feature is not ours to do.
    /// </summary>
    public static IReadOnlyList<InstallStep> ForUninstall(InstallOptions o) => Reverse(o with
    {
        InstallDirectory = NormalizeInstallDirectory(o.InstallDirectory),
    });

    private static IReadOnlyList<InstallStep> Reverse(InstallOptions o) => new InstallStep[]
    {
        new RemoveSetting(SettingsKey),
        new RemoveEventSource(EventSource),
        new RemoveService(ServiceName),
        new RemovePrinter(PrinterName),
        new RemovePort(PortName),
        new RemoveDirectory(o.BufferDirectory),
        new RemoveFile(ExecutablePath(o.InstallDirectory)),
        new RemoveDirectoryIfEmpty(o.InstallDirectory),
        // Last: if anything above failed, the entry stays so the person can run the uninstall again from Apps & Features.
        new RemoveUninstallEntry(UninstallKey),
    };
}
