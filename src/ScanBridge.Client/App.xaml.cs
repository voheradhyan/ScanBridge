using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.Versioning;
using System.Windows;
using Forms = System.Windows.Forms;
using PrintBridge.Core;
using ScanBridge.Agent;
using ScanBridge.Common;
using CommonLog = ScanBridge.Common.Log;
using MessageBox = System.Windows.MessageBox;

namespace ScanBridge.Client;

/// <summary>
/// Tray application host.
///
/// The agent starts with the application and keeps running while the window is hidden —
/// closing the window must not take scanner redirection away from a live RDP session, so
/// ShutdownMode is OnExplicitShutdown and only the tray's Exit command really quits.
/// </summary>
[SupportedOSPlatform("windows")]
// Fully qualified: enabling WinForms for NotifyIcon brings a second Application type into
// scope through implicit usings.
public partial class App : System.Windows.Application
{
    private Forms.NotifyIcon? _trayIcon;
    private AgentHost? _host;
    private CancellationTokenSource? _shutdown;
    private MainWindow? _window;
    private Task? _agentTask;

    // The PrintBridge half. Independent of the scan agent: a failure to start or run it is logged
    // and shown, and never stops scanning.
    private PrintAgentHost? _printHost;
    private MainPrintViewModel? _printVm;
    private Task? _printTask;
    private Icon[] _stateIcons = Array.Empty<Icon>();

    private LanListener? _lanListener;
    private Task? _lanTask;
    private Mutex? _singleInstance;

    /// <summary>
    /// Per-session, per-user. "Local\" scopes it to the logon session, which is right: on a
    /// machine with fast user switching each user gets their own agent and their own pipe.
    /// </summary>
    private const string SingleInstanceName = @"Local\ScanBridge.Agent.SingleInstance";

    /// <summary>
    /// Set by a second copy of the application to ask the running one to show its window.
    /// Same "Local\" scoping as the mutex, for the same reason.
    /// </summary>
    private const string ShowWindowEventName = @"Local\ScanBridge.Agent.ShowWindow";

    private EventWaitHandle? _showWindowSignal;
    private CancellationTokenSource? _showWindowListener;

    /// <summary>
    /// Waits for a later copy of the application to ask for the window, and shows it.
    ///
    /// A background thread rather than a timer: it costs nothing while idle and responds
    /// immediately, and the alternative — polling — would mean the shortcut feels dead for up
    /// to the poll interval.
    /// </summary>
    /// <summary>
    /// Is this the copy that was installed, or a downloaded file someone has just double-clicked?
    ///
    /// Compared as full paths rather than by asking whether anything is installed at all: a
    /// person who already has ScanBridge and opens a newer download is upgrading, and the honest
    /// answer to that click is the setup window, not a second tray agent running out of their
    /// Downloads folder.
    /// </summary>
    private static bool RunningFromInstallDirectory()
    {
        string? running = Environment.ProcessPath;
        if (running is null) return true;   // cannot tell; behave as before rather than surprise

        try
        {
            string here = Path.GetFullPath(Path.GetDirectoryName(running) ?? string.Empty);
            string installed = Path.GetFullPath(
                ClientInstaller.InstalledDirectory() ?? ClientInstaller.DefaultDirectory);

            return string.Equals(here.TrimEnd('\\'), installed.TrimEnd('\\'),
                                 StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return true;
        }
    }

    private void StartShowWindowListener()
    {
        _showWindowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        _showWindowListener = new CancellationTokenSource();

        CancellationToken token = _showWindowListener.Token;
        var thread = new Thread(() =>
        {
            WaitHandle[] handles = { _showWindowSignal, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(handles) != 0) return;
                _ = Dispatcher.BeginInvoke(ShowWindow);
            }
        })
        {
            IsBackground = true,
            Name = "ScanBridge.ShowWindow",
        };
        thread.Start();
    }


    /// <summary>
    /// Switches that ask for a one-shot answer on the command line instead of the tray
    /// application: the diagnostics that have to work on a PC where scanning does not.
    /// </summary>
    private static readonly string[] ConsoleRoles =
    {
        "--enumerate-once", "--pairing-code", "--headless", "--help", "-?", "/?",
        "--install", "--uninstall", "--extract", "--print-test-page",
    };

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    private static int RunCommandLine(string[] args)
    {
        string role = args[0].ToLowerInvariant();

        return role switch
        {
            "--install" => ClientInstaller.Install(ValueAfter(args, "--to")),
            "--uninstall" => ClientInstaller.Uninstall(),
            "--extract" => ExtractPayload(ValueAfter(args, "--extract")),
            "--print-test-page" => PrintRuntime.RunTestPageCommand(),
            "--help" or "-?" or "/?" => PrintUsage(),
            _ => ScanBridge.Agent.Program.RunAsync(args).GetAwaiter().GetResult(),
        };
    }

    private static string? ValueAfter(string[] args, string name)
    {
        int index = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>
    /// Writes the carried files somewhere harmless and prints their hashes. Needs nothing
    /// installed and changes nothing, and answers the question that cannot be answered from
    /// outside: whether this executable really contains its payload. A build assembled without
    /// the native components produces an installer that looks identical and fails at the end.
    /// </summary>
    private static int ExtractPayload(string? directory)
    {
        if (directory is null)
        {
            Console.Error.WriteLine("Usage: --extract <folder>");
            return 2;
        }

        string[] names = EmbeddedPayload.Names().ToArray();
        if (names.Length == 0)
        {
            Console.Error.WriteLine(
                "This executable carries no payload. It was built without the native components " +
                "or the 32-bit host; rebuild with installer\\Build-All.ps1.");
            return 3;
        }

        foreach (string name in names)
        {
            string destination = Path.Combine(directory, name.Replace('/', Path.DirectorySeparatorChar));
            string hash = EmbeddedPayload.Extract(name, destination);
            var written = new FileInfo(destination);
            Console.WriteLine($"{name,-36} {written.Length,11:N0} bytes  sha256:{hash}");
        }

        return 0;
    }

    private static int PrintUsage()
    {
        Console.WriteLine($"""
            RemoteBridge Suite — the half that runs on your PC.

            Makes this PC's scanner and printers usable by applications running in your
            Remote Desktop session on a server. ScanBridge is the scanner half, PrintBridge
            the printer half.

              --install [--to <folder>]  install for the current user and start it
                                         (default: {ClientInstaller.DefaultDirectory})
              --uninstall                remove it
              --enumerate-once           list the scanners this PC can see, then exit
              --pairing-code             print the code that pairs this PC with a session
              --print-test-page          print a test page on the printer PrintBridge would use
                                         (exit code 0 when it was printed, 1 otherwise)
              --extract <folder>         write out the carried files and their hashes
              --help                     this text

            Run with no arguments to start the tray application.

            Do not run this as an administrator: everything it installs belongs to one user,
            and an elevated install puts it in the wrong account while appearing to succeed.
            """);
        return 0;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // The headless agent used to be a second executable. It is a role of this one now, so
        // there is one file on the user's PC rather than two that could be different builds.
        //
        // A WinExe has no console of its own, so it borrows the one it was launched from —
        // without this, output from these switches goes nowhere and the command looks broken.
        // The 64-bit scan host. Started by the agent as a fresh process for every job, so a
        // vendor driver that leaks, hangs or calls ExitProcess still costs one job and nothing
        // else — same executable, separate process. No console: it speaks over a pipe.
        if (e.Args.Contains("--scan-host", StringComparer.OrdinalIgnoreCase))
        {
            Environment.Exit(ScanHost.Program.Run(e.Args));
            return;
        }

        if (e.Args.Any(a => ConsoleRoles.Contains(a, StringComparer.OrdinalIgnoreCase)))
        {
            AttachConsole(-1);   // ATTACH_PARENT_PROCESS
            int code = RunCommandLine(e.Args);
            Console.Out.Flush();

            // Environment.Exit, not Shutdown: Shutdown() during OnStartup leaves the process
            // exit code at -1 regardless of what is passed to it, and CHECK-MY-SCANNER.bat and
            // anything else scripted around these switches reads errorlevel to decide whether
            // the machine is healthy.
            Environment.Exit(code);
            return;
        }

        // Double-clicked from wherever it was downloaded, rather than started from the copy that
        // was installed: show setup instead of silently starting a tray icon.
        //
        // The discriminator is which file is running, not whether anything is installed. Someone
        // who already has ScanBridge and double-clicks a newer download wants to upgrade, and
        // starting a second tray agent from their Downloads folder is never what they meant —
        // it would run, work, and disappear the next time they cleared that folder.
        if (e.Args.Length == 0 && !RunningFromInstallDirectory())
        {
            Environment.Exit(Setup.SetupHost.Run(ClientInstaller.SetupPlan()));
            return;
        }

        // Only one agent may run per session: the second one would fail to create the agent
        // pipe (by design - FILE_FLAG_FIRST_PIPE_INSTANCE is what stops another process
        // hijacking the name) and die with an error the user cannot act on. Catching it here
        // turns that into "it is already running", which is what actually happened.
        _singleInstance = new Mutex(initiallyOwned: true, SingleInstanceName, out bool createdNew);
        if (!createdNew)
        {
            // Hand over to the copy that is already running and leave quietly.
            //
            // This used to show "ScanBridge is already running" and exit, which is true but
            // useless: clicking the shortcut appeared to do nothing at all, and after an upgrade
            // it looked exactly like the shortcut was still opening the old version — the new
            // process really did start, saw the old one, and vanished without showing anything.
            // Signalling the running instance to show its window is what the user wanted from
            // the click in the first place.
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowWindowEventName);
                show.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // An older build is running and has no such event. Say so, rather than exiting
                // silently and looking broken.
                MessageBox.Show(
                    "ScanBridge is already running, but it is an older version that cannot " +
                    "be brought to the front.\n\n" +
                    "Right-click its icon near the clock (you may need the small arrow to see " +
                    "hidden icons) and choose Exit, then open ScanBridge again.",
                    "ScanBridge", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (UnauthorizedAccessException)
            {
                MessageBox.Show(
                    "ScanBridge is already running under a different account.",
                    "ScanBridge", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown(0);
            return;
        }

        StartShowWindowListener();

        // (RunningFromInstallDirectory is defined below; see the setup branch above.)

        CommonLog.Initialize("agent");
        AppPaths.EnsureDirectories();

        try
        {
            var runner = new ScanHostRunner(ResolveInstallDirectory());

            if (!runner.IsAvailable(true) && !runner.IsAvailable(false))
            {
                MessageBox.Show(
                    "ScanBridge.ScanHost.exe was not found.\n\n" +
                    "The installation is incomplete; no scanner can be reached.",
                    "ScanBridge", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(2);
                return;
            }

            byte[] secret = SecretStore.GetOrCreateLocalSecret();
            Log.Logger.Information("Shared secret loaded: key {Key}.", SecretStore.Fingerprint(secret));

            _host = new AgentHost(runner, secret);
            _shutdown = new CancellationTokenSource();

            // The agent runs for the lifetime of the process; a failure here is fatal to
            // redirection, so it is surfaced rather than swallowed.
            _agentTask = Task.Run(async () =>
            {
                try
                {
                    await _host.RunAsync(_shutdown.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    CommonLog.Logger.Fatal(ex, "The agent stopped.");
                    _ = Dispatcher.BeginInvoke(() => MessageBox.Show(
                        $"Scanner redirection stopped:\n\n{ex.Message}",
                        "ScanBridge", MessageBoxButton.OK, MessageBoxImage.Error));
                }
            });

            // Direct connections from Remote Desktop servers, for when the virtual channel
            // cannot carry data. The secret is read per connection, not captured here, so a key
            // rewritten while this process runs does not disable the fallback.
            _lanListener = new LanListener(
                _host, () => PairingCode.KeyFor(SecretStore.GetOrCreatePairingSeed()));
            _lanTask = Task.Run(async () =>
            {
                try
                {
                    await _lanListener.RunAsync(_shutdown.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    // The primary transport is unaffected, so this is not fatal and must not
                    // put a dialog in front of somebody who is scanning perfectly happily.
                    CommonLog.Logger.Warning(ex, "The direct-connection listener stopped.");
                }
            });

            StartPrintHalf();

            _window = new MainWindow(_host, runner, _printVm);
            CreateTrayIcon();

            WarnIfPolicyBlocksTheAddIn();

            AgentConfig config = AgentConfig.Load();
            if (!config.MinimizeToTray) _window.Show();
        }
        catch (Exception ex)
        {
            CommonLog.Logger.Fatal(ex, "Startup failed.");
            MessageBox.Show($"ScanBridge could not start:\n\n{ex.Message}",
                            "ScanBridge", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    /// <summary>
    /// Brings up the PrintBridge session host and the Print tab's view model. Every step is
    /// contained: if any of it fails, scanning carries on and the Print tab is hidden.
    /// </summary>
    private void StartPrintHalf()
    {
        try
        {
            PrintLog.Initialize();
            var recent = new RecentJobs();
            var catalog = PrintRuntime.Catalog;
            string config = PrintRuntime.ConfigPath;

            var host = new PrintAgentHost(
                ProductIdentity.PrintBridge, PrintRuntime.PrintJobAsync, recent,
                target: () => PrintTarget.Info(catalog, config));
            _printHost = host;

            var vm = new MainPrintViewModel(
                catalog, config, host, recent, PrintRuntime.PrintTestPageAsync,
                targetSaved: () => _ = host.AnnounceTargetAsync(CancellationToken.None));
            vm.Changed += () => _ = Dispatcher.BeginInvoke(UpdateTrayState);
            _printVm = vm;

            // A failed job also gets a balloon, not just a dot on the icon (spec 6.3). Recent.Changed
            // fires once per finished job, newest first.
            recent.Changed += () =>
            {
                if (recent.Items.FirstOrDefault() is { } job && FailureBalloon.TextFor(job) is { } text)
                {
                    _ = Dispatcher.BeginInvoke(() =>
                        _trayIcon?.ShowBalloonTip(10_000, FailureBalloon.Title, text, Forms.ToolTipIcon.Warning));
                }
            };

            CancellationToken stop = _shutdown!.Token;
            _printTask = Task.Run(async () =>
            {
                try
                {
                    await host.RunAsync(stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    PrintLog.Logger.Fatal(ex, "The PrintBridge host stopped.");
                    _ = Dispatcher.BeginInvoke(() => _trayIcon?.ShowBalloonTip(
                        10_000, "RemoteBridge", "Printing from your remote session is unavailable: " + ex.Message,
                        Forms.ToolTipIcon.Warning));
                }
            });
        }
        catch (Exception ex)
        {
            CommonLog.Logger.Error(ex, "PrintBridge could not start; scanning is unaffected.");
            PrintLog.Logger.Error(ex, "PrintBridge could not start.");
            _printVm = null;
        }
    }

    /// <summary>
    /// Group policy silently preventing mstsc.exe from loading add-ins is the most common
    /// cause of a perfectly installed system doing nothing, so it is checked at startup
    /// rather than left for the user to discover.
    /// </summary>
    private void WarnIfPolicyBlocksTheAddIn()
    {
        string? reason = PluginRegistration.PolicyBlockReason();
        if (reason is null) return;

        CommonLog.Logger.Warning("RDP add-in policy problem: {Reason}", reason);
        _trayIcon?.ShowBalloonTip(10_000, "ScanBridge", reason, Forms.ToolTipIcon.Warning);
    }

    private void CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => ShowWindow());
        menu.Items.Add("Logs", null, (_, _) =>
            Process.Start(new ProcessStartInfo(AppPaths.LogDirectory) { UseShellExecute = true }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());

        Icon baseIcon = LoadTrayIcon();
        _stateIcons = BuildStateIcons(baseIcon);

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = baseIcon,
            Visible = true,
            Text = "RemoteBridge",
            ContextMenuStrip = menu,
        };
        UpdateTrayState();

        _trayIcon.DoubleClick += (_, _) => ShowWindow();
    }

    /// <summary>
    /// The tray icon for each print state: the application icon with a small status dot in the
    /// corner (none when not connected). Drawn rather than shipped, so there is nothing to go
    /// missing from an install and the dot colours match the theme's status colours.
    ///
    /// The base icon is assets/remotebridge.ico (embedded as ScanBridge.Icon.ico). Sized for a
    /// 16 px notification area: the dot is at least 9 px with a 1 px white ring, which keeps it
    /// readable against the navy tile, and the three states differ in hue (green, amber, red)
    /// rather than only in shade.
    /// </summary>
    private static Icon[] BuildStateIcons(Icon baseIcon)
    {
        var icons = new Icon[4];
        Color?[] dots = { null, Color.FromArgb(0x0B, 0x6B, 0x5D), Color.FromArgb(0xE8, 0xA3, 0x3D), Color.FromArgb(0xB4, 0x23, 0x18) };

        for (int i = 0; i < icons.Length; i++)
        {
            if (dots[i] is not { } dot) { icons[i] = baseIcon; continue; }

            try
            {
                using Bitmap bitmap = baseIcon.ToBitmap();
                using (Graphics g = Graphics.FromImage(bitmap))
                {
                    int d = Math.Max(9, (int)Math.Round(bitmap.Width * 0.6));
                    var area = new Rectangle(bitmap.Width - d, bitmap.Height - d, d, d);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using var ring = new SolidBrush(Color.White);
                    using var fill = new SolidBrush(dot);
                    g.FillEllipse(ring, area);
                    g.FillEllipse(fill, Rectangle.Inflate(area, -1, -1));
                }

                IntPtr handle = bitmap.GetHicon();
                try { icons[i] = (Icon)Icon.FromHandle(handle).Clone(); }
                finally { DestroyIcon(handle); }
            }
            catch (Exception)
            {
                icons[i] = baseIcon; // a plain icon is better than none
            }
        }

        return icons;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    /// <summary>Shows the print state on the tray icon and its tooltip. Call on the UI thread.</summary>
    private void UpdateTrayState()
    {
        if (_trayIcon is null || _printVm is null || _stateIcons.Length != 4) return;

        TrayState state = _printVm.State;
        _trayIcon.Icon = _stateIcons[(int)state];

        // NotifyIcon.Text is limited to 63 characters.
        string text = "RemoteBridge: " + MainPrintViewModel.Describe(state);
        _trayIcon.Text = text.Length <= 63 ? text : text[..63];
    }

    /// <summary>
    /// The tray icon, taken from inside this executable.
    ///
    /// It used to be read from a file next to the program, which stopped being a place that
    /// exists: packed as a single file there is nothing beside the executable at all. Reading
    /// it from the assembly also means the icon cannot go missing from an install.
    ///
    /// The size is asked for explicitly. The .ico carries seven frames, and letting the
    /// constructor pick gives whichever Windows considers closest — usually the 32-pixel one,
    /// scaled down to 16 and slightly soft. SystemInformation.SmallIconSize is what the
    /// notification area is actually going to draw.
    /// </summary>
    private static Icon LoadTrayIcon()
    {
        try
        {
            using Stream? embedded = typeof(App).Assembly
                .GetManifestResourceStream("ScanBridge.Icon.ico");

            if (embedded is not null)
            {
                System.Drawing.Size wanted = Forms.SystemInformation.SmallIconSize;
                return new Icon(embedded, wanted);
            }
        }
        catch (Exception)
        {
            // A missing or malformed icon is not a reason to leave the user with no tray
            // presence at all; the agent behind it still works.
        }

        string path = Path.Combine(AppContext.BaseDirectory, "ScanBridge.ico");
        if (File.Exists(path))
        {
            try { return new Icon(path); }
            catch (ArgumentException) { /* fall through to the stock icon */ }
        }

        return SystemIcons.Application;
    }

    private void ShowWindow()
    {
        if (_window is null) return;

        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();

        // Windows refuses focus to a process the user did not just interact with, and when the
        // request came from a second copy of the application the click landed on *that* process,
        // not this one. Without the nudge the window is restored behind everything and the
        // shortcut still looks dead. Topmost is set and immediately cleared so the window comes
        // forward once rather than staying pinned above other applications.
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }

    private void ExitApplication()
    {
        _window?.AllowExit();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _shutdown?.Cancel();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }

        try
        {
            _agentTask?.Wait(TimeSpan.FromSeconds(3));
            _lanTask?.Wait(TimeSpan.FromSeconds(3));
            _printTask?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // Already logged by the agent task.
        }

        _host?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        _printVm?.Dispose();
        _printHost?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        _shutdown?.Dispose();

        _showWindowListener?.Cancel();
        _showWindowListener?.Dispose();
        _showWindowSignal?.Dispose();

        if (_singleInstance is not null)
        {
            try { _singleInstance.ReleaseMutex(); } catch (ApplicationException) { /* not owned */ }
            _singleInstance.Dispose();
            _singleInstance = null;
        }

        CommonLog.Logger.Information("Agent stopped.");
        CommonLog.Shutdown();
        PrintLog.Shutdown();

        base.OnExit(e);
    }

    private static string ResolveInstallDirectory()
    {
        string baseDirectory = AppContext.BaseDirectory;

        if (Directory.Exists(Path.Combine(baseDirectory, "x64")) ||
            Directory.Exists(Path.Combine(baseDirectory, "x86")))
        {
            return baseDirectory;
        }

        return Directory.Exists(AppPaths.InstallDirectory) ? AppPaths.InstallDirectory : baseDirectory;
    }
}
