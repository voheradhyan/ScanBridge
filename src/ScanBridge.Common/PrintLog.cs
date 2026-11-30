using System.Runtime.Versioning;
using Serilog;
using Serilog.Events;

namespace ScanBridge.Common;

/// <summary>
/// The PrintBridge log. Separate from <see cref="Log"/>, which is bound to ScanBridge's folders
/// and registry key, because PrintBridge processes must log under PrintBridge's own folders: the
/// PC process hosts both products, and the check and log-collection scripts look in
/// PrintBridge's folders only.
///
/// On a PC or in a user's session agent it writes <c>%LocalAppData%\PrintBridge\logs\&lt;component&gt;-*.log</c>.
/// With <c>machineWide</c> (the service, LocalSystem) it writes <c>%ProgramData%\PrintBridge\logs</c>.
/// Sizes, page counts and job ids are logged, never document content.
/// </summary>
[SupportedOSPlatform("windows")]
public static class PrintLog
{
    private static ILogger _logger = Serilog.Core.Logger.None;
    private static bool _initialised;

    public static ILogger Logger => _logger;

    /// <param name="useEventLog">
    /// Also writes errors to the Windows event log under the PrintBridge source. Only the service
    /// asks for this: the installer registers the source, and a user-level process cannot.
    /// </param>
    public static void Initialize(string component = "print", bool machineWide = false, bool useEventLog = false)
    {
        if (_initialised) return;
        _initialised = true;

        try
        {
            ProductIdentity identity = ProductIdentity.PrintBridge;
            var paths = new ProductPaths(identity);
            string directory = machineWide ? paths.MachineLogDirectory : paths.LogDirectory;
            Directory.CreateDirectory(directory);

            LoggerConfiguration configuration = new LoggerConfiguration()
                .MinimumLevel.Information()
                .Enrich.WithProperty("Pid", Environment.ProcessId)
                .WriteTo.File(
                    Path.Combine(directory, $"{component}-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    fileSizeLimitBytes: 32L * 1024 * 1024,
                    rollOnFileSizeLimit: true,
                    shared: true,
                    outputTemplate:
                        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] [{Pid}] {Message:lj}{NewLine}{Exception}");

            if (useEventLog)
            {
                try
                {
                    configuration = configuration.WriteTo.EventLog(
                        source: identity.EventLogSource, manageEventSource: false,
                        restrictedToMinimumLevel: LogEventLevel.Error);
                }
                catch (Exception)
                {
                    // The source is registered by the installer; without it the file sink remains.
                }
            }

            _logger = configuration.CreateLogger();
        }
        catch (Exception)
        {
            // No log folder is not a reason to stop printing; the logger stays a no-op.
        }
    }

    public static void Shutdown()
    {
        (_logger as IDisposable)?.Dispose();
        _logger = Serilog.Core.Logger.None;
        _initialised = false;
    }
}
