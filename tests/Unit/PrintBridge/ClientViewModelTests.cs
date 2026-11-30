using PrintBridge.Core;
using ScanBridge.Protocol;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

public sealed class ClientViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-vm-" + Guid.NewGuid().ToString("N"));

    public ClientViewModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string ConfigPath => Path.Combine(_dir, "config.json");

    private sealed class FakeCatalog : IPrinterCatalog
    {
        public List<LocalPrinter> Printers { get; } = new();
        public Dictionary<string, PrinterOptions> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Default { get; set; }

        public IReadOnlyList<LocalPrinter> List() => Printers;
        public PrinterOptions Capabilities(string name) => Options[name];
        public string? WindowsDefault() => Default;
    }

    private sealed class FakeActivity : IPrintActivity
    {
        private int _links, _jobs;
        public int ConnectedLinks { get => _links; set { _links = value; Changed?.Invoke(); } }
        public int ActiveJobs { get => _jobs; set { _jobs = value; Changed?.Invoke(); } }
        public event Action? Changed;
    }

    private static readonly PrinterOptions Simplex = new(
        new[] { Duplex.OneSided }, false, new[] { "ISOA4" }, Array.Empty<(string, string)>(), 99);

    private static readonly PrinterOptions Duplexer = new(
        new[] { Duplex.OneSided, Duplex.LongEdge, Duplex.ShortEdge }, true, new[] { "ISOA4", "NorthAmericaLetter" },
        new (string, string)[] { ("Tray1", "Tray 1"), ("Tray2", "Tray 2") }, 99);

    private static FakeCatalog TwoPrinters()
    {
        var c = new FakeCatalog { Default = "Office" };
        c.Printers.Add(new LocalPrinter("Office", true, true));
        c.Printers.Add(new LocalPrinter("Label", false, true));
        c.Options["Office"] = Duplexer;
        c.Options["Label"] = Simplex;
        return c;
    }

    private MainPrintViewModel Make(IPrinterCatalog catalog, FakeActivity? activity = null, RecentJobs? recent = null,
        Func<string, PrintSettings, CancellationToken, Task<(PrintStatus, int, string)>>? test = null) =>
        new(catalog, ConfigPath, activity ?? new FakeActivity(), recent ?? new RecentJobs(),
            test ?? ((_, _, _) => Task.FromResult((PrintStatus.Printed, 1, "ok"))));

    [Fact]
    public void Starts_on_the_windows_default_when_nothing_is_saved()
    {
        using var vm = Make(TwoPrinters());

        Assert.Equal("Office", vm.SelectedPrinter);
        Assert.True(vm.FollowWindowsDefault);
        Assert.Equal(2, vm.Printers.Count);
    }

    [Fact]
    public void Switching_printers_keeps_each_printers_settings()
    {
        using var vm = Make(TwoPrinters());

        vm.SelectPrinter("Office");
        vm.Settings = vm.Settings with { Copies = 3, Duplex = Duplex.LongEdge, InputBin = "Tray2" };
        vm.SelectPrinter("Label");
        Assert.Equal(new PrintSettings(), vm.Settings);
        vm.Settings = vm.Settings with { Copies = 7 };

        vm.SelectPrinter("Office");
        Assert.Equal(3, vm.Settings.Copies);
        Assert.Equal(Duplex.LongEdge, vm.Settings.Duplex);
        Assert.Equal("Tray2", vm.Settings.InputBin);

        vm.SelectPrinter("Label");
        Assert.Equal(7, vm.Settings.Copies);
    }

    [Fact]
    public void Saved_settings_and_target_survive_a_restart()
    {
        var catalog = TwoPrinters();
        using (var vm = Make(catalog))
        {
            vm.SelectPrinter("Label");
            vm.Settings = vm.Settings with { Copies = 2 };
            vm.Save();
        }

        using var again = Make(catalog);
        Assert.Equal("Label", again.SelectedPrinter);
        Assert.False(again.FollowWindowsDefault);
        Assert.Equal(2, again.Settings.Copies);
        Assert.Equal("Label", SettingsStore.Load(ConfigPath).TargetPrinter);
    }

    [Fact]
    public void Following_the_windows_default_saves_an_empty_target()
    {
        using var vm = Make(TwoPrinters());
        vm.SelectPrinter("Label");
        vm.SetFollowWindowsDefault(true);
        vm.Save();

        Assert.Equal("Office", vm.SelectedPrinter);
        Assert.Equal(string.Empty, SettingsStore.Load(ConfigPath).TargetPrinter);
    }

    [Fact]
    public void Options_hide_duplex_for_simplex_printer()
    {
        using var vm = Make(TwoPrinters());

        vm.SelectPrinter("Label");
        Assert.False(vm.ShowDuplex);
        Assert.False(vm.ShowColor);
        Assert.False(vm.ShowInputBin);
        Assert.True(vm.ShowPaperSize);

        vm.SelectPrinter("Office");
        Assert.True(vm.ShowDuplex);
        Assert.True(vm.ShowColor);
        Assert.True(vm.ShowInputBin);
    }

    [Fact]
    public void Unknown_saved_bin_is_dropped_when_printer_lacks_it()
    {
        var config = new PrintBridgeConfig { TargetPrinter = "Label" };
        config.PerPrinter["Label"] = new PrintSettings(Copies: 2, Duplex: Duplex.LongEdge, Color: ColorMode.Color,
            PaperSize: "Tabloid", InputBin: "Tray9");
        SettingsStore.Save(config, ConfigPath);

        using var vm = Make(TwoPrinters());

        Assert.Equal("Label", vm.SelectedPrinter);
        Assert.Null(vm.Settings.InputBin);
        Assert.Equal(Duplex.PrinterDefault, vm.Settings.Duplex);
        Assert.Equal(ColorMode.PrinterDefault, vm.Settings.Color);
        Assert.Null(vm.Settings.PaperSize);
        Assert.Equal(2, vm.Settings.Copies); // still valid, kept
    }

    [Fact]
    public void Unreadable_capabilities_keep_saved_settings_and_save_does_not_erase_them()
    {
        var saved = new PrintSettings(Copies: 4, Duplex: Duplex.LongEdge, PaperSize: "ISOA4", InputBin: "Tray2");
        var config = new PrintBridgeConfig { TargetPrinter = "Office" };
        config.PerPrinter["Office"] = saved;
        SettingsStore.Save(config, ConfigPath);

        var catalog = new ThrowingCatalog { Default = "Office" };
        catalog.Printers.Add(new LocalPrinter("Office", true, true));

        using (var vm = Make(catalog))
        {
            Assert.Equal(saved, vm.Settings);
            vm.Save();
        }

        Assert.Equal(saved, SettingsStore.Load(ConfigPath).PerPrinter["Office"]);
    }

    private sealed class ThrowingCatalog : IPrinterCatalog
    {
        public List<LocalPrinter> Printers { get; } = new();
        public string? Default { get; set; }
        public IReadOnlyList<LocalPrinter> List() => Printers;
        public PrinterOptions Capabilities(string name) => throw new InvalidOperationException("driver");
        public string? WindowsDefault() => Default;
    }

    [Fact]
    public void A_saved_bin_the_printer_has_is_kept()
    {
        var config = new PrintBridgeConfig { TargetPrinter = "Office" };
        config.PerPrinter["Office"] = new PrintSettings(InputBin: "Tray2");
        SettingsStore.Save(config, ConfigPath);

        using var vm = Make(TwoPrinters());

        Assert.Equal("Tray2", vm.Settings.InputBin);
    }

    [Fact]
    public void A_saved_printer_that_is_gone_falls_back_to_the_default()
    {
        var config = new PrintBridgeConfig { TargetPrinter = "Removed" };
        SettingsStore.Save(config, ConfigPath);

        using var vm = Make(TwoPrinters());

        Assert.Equal("Office", vm.SelectedPrinter);
    }

    [Fact]
    public void State_is_LastJobFailed_after_a_failed_job_and_Printing_while_one_runs()
    {
        var activity = new FakeActivity();
        var recent = new RecentJobs();
        using var vm = Make(TwoPrinters(), activity, recent);

        Assert.Equal(TrayState.NotConnected, vm.State);

        activity.ConnectedLinks = 1;
        Assert.Equal(TrayState.Connected, vm.State);

        activity.ActiveJobs = 1;
        Assert.Equal(TrayState.Printing, vm.State);

        activity.ActiveJobs = 0;
        recent.Add(new RecentJob(DateTime.Now, "a.docx", "Office", 0, PrintStatus.PrinterError, "paper jam"));
        Assert.Equal(TrayState.LastJobFailed, vm.State);

        // A later success clears the failed state.
        recent.Add(new RecentJob(DateTime.Now, "b.docx", "Office", 2, PrintStatus.Printed, ""));
        Assert.Equal(TrayState.Connected, vm.State);
    }

    [Fact]
    public void A_cancelled_job_is_not_a_failure()
    {
        var recent = new RecentJobs();
        using var vm = Make(TwoPrinters(), new FakeActivity { ConnectedLinks = 1 }, recent);

        recent.Add(new RecentJob(DateTime.Now, "a", "Office", 0, PrintStatus.Cancelled, "Cancelled."));

        Assert.Equal(TrayState.Connected, vm.State);
    }

    [Fact]
    public async Task Test_page_prints_one_copy_on_the_selected_printer_and_is_recorded()
    {
        string? printedOn = null;
        PrintSettings? used = null;
        var recent = new RecentJobs();
        using var vm = Make(TwoPrinters(), recent: recent, test: (p, s, _) =>
        {
            printedOn = p;
            used = s;
            return Task.FromResult((PrintStatus.Printed, 1, "sent"));
        });

        vm.SelectPrinter("Label");
        vm.Settings = vm.Settings with { Copies = 5 };
        await vm.PrintTestPageAsync();

        Assert.Equal("Label", printedOn);
        Assert.Equal(1, used!.Copies);
        Assert.Equal("Test page", recent.Items[0].Document);
        Assert.Equal(PrintStatus.Printed, recent.Items[0].Status);
    }

    [Fact]
    public async Task A_throwing_test_page_is_reported_not_thrown()
    {
        var recent = new RecentJobs();
        using var vm = Make(TwoPrinters(), recent: recent, test: (_, _, _) => throw new InvalidOperationException("driver"));

        await vm.PrintTestPageAsync();

        Assert.Equal(PrintStatus.PrinterError, recent.Items[0].Status);
        Assert.Equal(TrayState.LastJobFailed, vm.State);
    }

    [Fact]
    public async Task State_is_Printing_while_the_test_page_runs()
    {
        var gate = new TaskCompletionSource<(PrintStatus, int, string)>();
        using var vm = Make(TwoPrinters(), test: (_, _, _) => gate.Task);

        Task running = vm.PrintTestPageAsync();
        Assert.Equal(TrayState.Printing, vm.State);

        gate.SetResult((PrintStatus.Printed, 1, "ok"));
        await running;
        Assert.NotEqual(TrayState.Printing, vm.State);
    }

    [Fact]
    public void Changed_is_raised_when_activity_changes()
    {
        var activity = new FakeActivity();
        using var vm = Make(TwoPrinters(), activity);
        int raised = 0;
        vm.Changed += () => raised++;

        activity.ConnectedLinks = 1;

        Assert.Equal(1, raised);
    }
}
