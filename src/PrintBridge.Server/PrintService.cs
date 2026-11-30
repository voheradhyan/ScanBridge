using System.Runtime.Versioning;
using System.ServiceProcess;
using ScanBridge.Common;
using ScanBridge.Rdp;

namespace PrintBridge.Server;

/// <summary>
/// The PrintBridge service (LocalSystem). Two jobs: keep one print session agent alive inside every
/// connected RDP session, and serve the spool port, taking each job the spooler writes and delivering
/// it to its owner's PC.
///
/// Wiring: <see cref="SpoolCapture"/> -> <see cref="JobDispatcher"/> -> one <see cref="SessionQueue"/>
/// per user (with the 60 s not-connected rule) -> <see cref="AgentJobDelivery"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PrintService : ServiceBase
{
    private SessionLauncher? _launcher;
    private CancellationTokenSource? _cts;
    private Task? _run;

    public PrintService()
    {
        ServiceName = ServerInstallPlan.ServiceName;
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
        CanStop = true;
        AutoLog = false;
    }

    /// <summary>Public so <c>--console</c> can run the same start-up in the foreground.</summary>
    public void Start(string[] args) => OnStart(args);

    public void StopService() => OnStop();

    protected override void OnStart(string[] args)
    {
        var paths = new ProductPaths(ProductIdentity.PrintBridge);

        // The data folder must be ours before anything is written to it (and before the log opens in
        // it): a standard user could have pre-created it, or made a part of it a junction.
        string? untrusted = null;
        foreach (string folder in new[] { paths.Root, Path.Combine(paths.Root, "spool"), paths.MachineLogDirectory })
        {
            untrusted = ProtectedFolder.RefusalForService(folder);
            if (untrusted is not null) break;
        }
        if (untrusted is not null)
        {
            new WindowsEventSink().CaptureFailed(null,
                $"the PrintBridge data folder cannot be trusted ({untrusted}); the service is not starting. " +
                "Run the PrintBridge installer again as an administrator to recreate it.");
            throw new InvalidOperationException("The PrintBridge data folder cannot be trusted: " + untrusted);
        }

        paths.EnsureDirectories(machineWide: true);
        PrintLog.Initialize("printservice", machineWide: true, useEventLog: true);

        // The agent is this same executable in another role.
        string agentPath = Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, ServerInstallPlan.ProgramFileName);
        if (!File.Exists(agentPath))
        {
            PrintLog.Logger.Fatal("Cannot locate this executable at {Path}.", agentPath);
            throw new FileNotFoundException("The server executable could not be located.", agentPath);
        }

        // The buffer holds other people's documents: SYSTEM and Administrators only (JobBuffer applies
        // SecureDirectory.HardenForSystemOnly). Anything left from a previous run is swept before capture begins.
        var buffer = new JobBuffer(Path.Combine(paths.Root, "spool"));
        buffer.Sweep();

        _cts = new CancellationTokenSource();
        var directory = new WtsSessionDirectory();
        var spooler = new SpoolerJobControl();
        var events = new WindowsEventSink();
        var notifier = new WtsUserNotifier();
        _launcher = new SessionLauncher(agentPath);
        // The pipe server must be the agent this launcher started for the session (and run as the owner).
        var delivery = new AgentJobDelivery(directory, new PipeServerVerifier(_launcher.AgentPid));
        var dispatcher = new JobDispatcher(
            () => new SessionQueue(directory, delivery, spooler, buffer, events, ct: _cts.Token, notifier: notifier), buffer);
        var capture = new SpoolCapture(buffer, events, spooler);

        PrintLog.Logger.Information("PrintBridge service started.");

        // Sessions that were connected before the service started still need agents.
        foreach (RdpSession session in RdpSessionInfo.Enumerate().Where(s => s.IsUsable))
        {
            PrintLog.Logger.Information("Attaching to existing session {Session}.", session.SessionId);
            _launcher.Start(session.SessionId);
        }

        _run = Task.Run(async () =>
        {
            try
            {
                await dispatcher.RunAsync(capture, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // The spool port is the service's whole purpose; without it, stop so the recovery
                // actions restart the service rather than leave a printer that silently does nothing.
                PrintLog.Logger.Fatal(ex, "The spool port stopped serving.");
                ExitCode = 1;
                // On another thread: OnStop waits for this loop to finish, which it cannot do from inside it.
                ThreadPool.QueueUserWorkItem(_ => Stop());
            }
        });
    }

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        uint sessionId = (uint)change.SessionId;

        switch (change.Reason)
        {
            case SessionChangeReason.RemoteConnect:
            case SessionChangeReason.SessionLogon:
            case SessionChangeReason.SessionUnlock:
                // Only remote sessions get an agent; a console logon has no channel to open.
                if (RdpSessionInfo.IsRemoteSession(sessionId))
                {
                    PrintLog.Logger.Information("Session {Session}: {Reason}.", sessionId, change.Reason);
                    _launcher?.Start(sessionId, setDefaultPrinter: AppliesDefaultPrinter(change.Reason));
                }
                break;

            case SessionChangeReason.RemoteDisconnect:
            case SessionChangeReason.SessionLogoff:
                PrintLog.Logger.Information("Session {Session}: {Reason}.", sessionId, change.Reason);
                _launcher?.Stop(sessionId);
                break;

            default:
                break;
        }
    }

    /// <summary>The default printer is applied at logon only: not on reconnect or unlock, which would override the user's own choice.</summary>
    public static bool AppliesDefaultPrinter(SessionChangeReason reason) => reason == SessionChangeReason.SessionLogon;

    protected override void OnStop()
    {
        PrintLog.Logger.Information("PrintBridge service stopping.");
        _cts?.Cancel();
        try { _run?.Wait(TimeSpan.FromSeconds(10)); }
        catch (AggregateException) { /* already logged by the run loop */ }

        _launcher?.StopAll();
        _launcher?.Dispose();
        _launcher = null;
        _cts?.Dispose();
        _cts = null;
        PrintLog.Shutdown();
    }

    protected override void OnShutdown() => OnStop();
}
