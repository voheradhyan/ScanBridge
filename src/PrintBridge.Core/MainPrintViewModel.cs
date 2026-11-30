using ScanBridge.Protocol;

namespace PrintBridge.Core;

/// <summary>What the tray icon shows. Priority when several apply: Printing, LastJobFailed, Connected, NotConnected.</summary>
public enum TrayState { NotConnected, Connected, Printing, LastJobFailed }

/// <summary>
/// Everything the Print tab shows and edits, with no WPF types so it can be tested directly.
/// The tab renders from this and calls back into it; it never touches settings or printers itself.
///
/// Edits are held in memory per printer (so switching printers and back keeps each one's
/// settings) and written to disk by <see cref="Save"/>.
/// </summary>
public sealed class MainPrintViewModel : IDisposable
{
    private static readonly PrinterOptions NoOptions = new(
        Array.Empty<Duplex>(), false, Array.Empty<string>(), Array.Empty<(string Id, string Display)>(), 1);

    private readonly IPrinterCatalog _catalog;
    private readonly string _configPath;
    private readonly IPrintActivity _activity;
    private readonly Func<string, PrintSettings, CancellationToken, Task<(PrintStatus Status, int Pages, string Message)>> _printTestPage;
    private readonly Action? _targetSaved;
    private readonly PrintBridgeConfig _config;
    private int _testPagesRunning;

    /// <param name="printTestPage">Prints the generated test page on a named printer with given settings, through the same path as a real job.</param>
    /// <param name="targetSaved">Called after <see cref="Save"/>, so the server can be told the target changed.</param>
    public MainPrintViewModel(
        IPrinterCatalog catalog,
        string configPath,
        IPrintActivity activity,
        RecentJobs recent,
        Func<string, PrintSettings, CancellationToken, Task<(PrintStatus Status, int Pages, string Message)>> printTestPage,
        Action? targetSaved = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _configPath = configPath ?? throw new ArgumentNullException(nameof(configPath));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        Recent = recent ?? throw new ArgumentNullException(nameof(recent));
        _printTestPage = printTestPage ?? throw new ArgumentNullException(nameof(printTestPage));
        _targetSaved = targetSaved;

        _config = SettingsStore.Load(configPath);
        FollowWindowsDefault = string.IsNullOrEmpty(_config.TargetPrinter);

        Printers = Array.Empty<LocalPrinter>();
        Options = NoOptions;
        SelectedPrinter = string.Empty;
        RefreshPrinters();

        _activity.Changed += OnSourceChanged;
        Recent.Changed += OnSourceChanged;
    }

    /// <summary>Raised on any thread when something the tab shows has changed.</summary>
    public event Action? Changed;

    public IReadOnlyList<LocalPrinter> Printers { get; private set; }

    public string SelectedPrinter { get; private set; }

    /// <summary>True when jobs follow whatever Windows' default printer is (nothing saved as the target).</summary>
    public bool FollowWindowsDefault { get; private set; }

    public string? WindowsDefault => _catalog.WindowsDefault();

    public PrinterOptions Options { get; private set; }

    /// <summary>The selected printer's settings. Setting it stores them in memory for that printer.</summary>
    public PrintSettings Settings
    {
        get => _settings;
        set
        {
            _settings = value ?? throw new ArgumentNullException(nameof(value));
            if (SelectedPrinter.Length > 0) _config.PerPrinter[SelectedPrinter] = _settings;
            Changed?.Invoke();
        }
    }

    private PrintSettings _settings = new();

    public RecentJobs Recent { get; }

    // Only offer what the printer reports. A simplex printer lists at most OneSided.
    public bool ShowDuplex => Options.Duplex.Any(d => d != Duplex.OneSided && d != Duplex.PrinterDefault);
    public bool ShowColor => Options.Color;
    public bool ShowPaperSize => Options.PaperSizes.Count > 0;
    public bool ShowInputBin => Options.InputBins.Count > 0;

    public bool SelectedPrinterOnline =>
        Printers.FirstOrDefault(p => Same(p.Name, SelectedPrinter))?.IsOnline ?? false;

    public TrayState State
    {
        get
        {
            if (_activity.ActiveJobs > 0 || Volatile.Read(ref _testPagesRunning) > 0) return TrayState.Printing;
            if (Recent.Items.FirstOrDefault() is { } last && IsFailure(last.Status)) return TrayState.LastJobFailed;
            return _activity.ConnectedLinks > 0 ? TrayState.Connected : TrayState.NotConnected;
        }
    }

    public static bool IsFailure(PrintStatus status) =>
        status is PrintStatus.PrinterNotFound or PrintStatus.PrinterError
               or PrintStatus.InvalidDocument or PrintStatus.TooLarge;

    public static string Describe(TrayState state) => state switch
    {
        TrayState.Connected => "Connected to a remote session",
        TrayState.Printing => "Printing",
        TrayState.LastJobFailed => "The last print job failed",
        _ => "Not connected to a remote session",
    };

    /// <summary>Re-reads the installed printers and keeps the selection if it still exists.</summary>
    public void RefreshPrinters()
    {
        Printers = _catalog.List();
        string? wanted = FollowWindowsDefault ? _catalog.WindowsDefault()
                         : SelectedPrinter.Length > 0 ? SelectedPrinter : _config.TargetPrinter;

        string? match = Printers.FirstOrDefault(p => Same(p.Name, wanted ?? string.Empty))?.Name
                        ?? Printers.FirstOrDefault(p => Same(p.Name, SelectedPrinter))?.Name
                        ?? TargetResolver.Resolve(string.Empty, Printers.Select(p => p.Name).ToList(),
                                                  _catalog.WindowsDefault()).Printer
                        ?? Printers.FirstOrDefault()?.Name;

        Load(match ?? string.Empty);
        Changed?.Invoke();
    }

    /// <summary>Chooses a printer explicitly and loads its saved settings and what it can do.</summary>
    public void SelectPrinter(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        FollowWindowsDefault = false;
        Load(Printers.FirstOrDefault(p => Same(p.Name, name))?.Name ?? name);
        Changed?.Invoke();
    }

    /// <summary>Switches between "always the Windows default printer" and an explicit choice.</summary>
    public void SetFollowWindowsDefault(bool follow)
    {
        FollowWindowsDefault = follow;
        if (follow && _catalog.WindowsDefault() is { } def) Load(def);
        Changed?.Invoke();
    }

    /// <summary>Writes the target and every printer's settings to the settings file.</summary>
    public void Save()
    {
        _config.TargetPrinter = FollowWindowsDefault ? string.Empty : SelectedPrinter;
        if (SelectedPrinter.Length > 0) _config.PerPrinter[SelectedPrinter] = Settings;
        SettingsStore.Save(_config, _configPath);
        _targetSaved?.Invoke();
        Changed?.Invoke();
    }

    /// <summary>
    /// Prints the generated page on the selected printer with its settings (one copy), through the
    /// same path as a real job, and records the outcome in the recent-jobs list.
    /// </summary>
    public async Task PrintTestPageAsync(CancellationToken ct = default)
    {
        string printer = SelectedPrinter;
        Interlocked.Increment(ref _testPagesRunning);
        Changed?.Invoke();

        (PrintStatus Status, int Pages, string Message) result;
        try
        {
            result = printer.Length == 0
                ? (PrintStatus.PrinterNotFound, 0, "No printer is selected.")
                : await _printTestPage(printer, Settings with { Copies = 1 }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = (PrintStatus.Cancelled, 0, "Cancelled.");
        }
        catch (Exception ex)
        {
            result = (PrintStatus.PrinterError, 0, ex.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _testPagesRunning);
        }

        Recent.Add(new RecentJob(DateTime.Now, "Test page", printer, result.Pages, result.Status, result.Message));
    }

    public void Dispose()
    {
        _activity.Changed -= OnSourceChanged;
        Recent.Changed -= OnSourceChanged;
    }

    private void OnSourceChanged() => Changed?.Invoke();

    private void Load(string name)
    {
        SelectedPrinter = name;
        if (name.Length == 0)
        {
            Options = NoOptions;
            _settings = new PrintSettings();
            return;
        }

        PrintSettings saved = SettingsStore.For(_config, name);
        try
        {
            Options = _catalog.Capabilities(name);
            _settings = Normalise(saved, Options);
        }
        catch (Exception)
        {
            // A driver that will not answer still lets the printer be chosen. What it can do is
            // unknown, not "nothing", so the saved settings are kept as they are (shown, and
            // written back unchanged by Save) rather than clamped against no options.
            Options = NoOptions;
            _settings = saved;
        }
    }

    /// <summary>
    /// Drops saved values the printer cannot honour (a bin it no longer has, duplex on a simplex
    /// model), so the window never shows a choice that does not exist.
    /// </summary>
    private static PrintSettings Normalise(PrintSettings s, PrinterOptions o) => s with
    {
        Copies = Math.Clamp(s.Copies, 1, Math.Max(1, o.MaxCopies)),
        Duplex = s.Duplex == Duplex.PrinterDefault || o.Duplex.Contains(s.Duplex) ? s.Duplex : Duplex.PrinterDefault,
        Color = s.Color == ColorMode.Color && !o.Color ? ColorMode.PrinterDefault : s.Color,
        PaperSize = s.PaperSize is { } p && o.PaperSizes.Any(x => Same(x, p)) ? s.PaperSize : null,
        InputBin = s.InputBin is { } b && o.InputBins.Any(x => x.Id == b) ? s.InputBin : null,
    };

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
