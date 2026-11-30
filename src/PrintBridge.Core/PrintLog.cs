using Serilog;
using ScanBridge.Common;

namespace PrintBridge.Core;

/// <summary>
/// The PC-side PrintBridge log: <c>%LocalAppData%\PrintBridge\logs\print-*.log</c>.
///
/// Separate from <see cref="ScanBridge.Common.Log"/> because that one is bound to ScanBridge's
/// folder, and this process hosts both products; the self-test script and the log collector both
/// look in PrintBridge's own folder. Sizes, page counts and job ids are logged, never content.
/// </summary>
public static class PrintLog
{
    private static ILogger _logger = Serilog.Core.Logger.None;
    private static bool _initialised;

    public static ILogger Logger => _logger;

    public static void Initialize(string component = "print")
    {
        if (_initialised) return;
        _initialised = true;

        try
        {
            string directory = new ProductPaths(ProductIdentity.PrintBridge).LogDirectory;
            Directory.CreateDirectory(directory);

            _logger = new LoggerConfiguration()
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
                        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] [{Pid}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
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
    }
}
