using PrintBridge.Server;
using PrintBridge.SessionAgent;
using ScanBridge.Protocol;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

public sealed class ServerInstallerPlanTests
{
    private static InstallOptions Options(bool xpsEnabled = false, bool setDefault = true) =>
        new(Path.Combine("C", "Program Files", "PrintBridge"),
            Path.Combine("C", "ProgramData", "PrintBridge"),
            Path.Combine("C", "ProgramData", "PrintBridge", "spool"),
            xpsEnabled, setDefault);

    [Fact]
    public void Install_plan_order_is_folders_feature_port_printer_service_eventlog_setting()
    {
        var steps = ServerInstallPlan.ForInstall(Options());

        Assert.Collection(steps,
            s => Assert.Equal(Options().DataDirectory, Assert.IsType<EnsureProtectedDirectory>(s).Path),
            s => Assert.Equal(Options().BufferDirectory, Assert.IsType<EnsureProtectedDirectory>(s).Path),
            s => Assert.Equal(Path.Combine(Options().DataDirectory, "logs"), Assert.IsType<EnsureProtectedDirectory>(s).Path),
            s => Assert.Equal("Printing-XPSServices-Features", Assert.IsType<EnableXpsFeature>(s).FeatureName),
            s => Assert.Equal(@"\\.\pipe\PrintBridge.Spool", Assert.IsType<AddSpoolPort>(s).PortName),
            s =>
            {
                var printer = Assert.IsType<AddPrinter>(s);
                Assert.Equal("PrintBridge", printer.PrinterName);
                Assert.Equal("Microsoft XPS Document Writer v4", printer.DriverName);
                Assert.Equal(@"\\.\pipe\PrintBridge.Spool", printer.PortName);
                Assert.False(printer.Shared); // ruling R15: sessions see local printers without sharing
            },
            s =>
            {
                var service = Assert.IsType<InstallService>(s);
                Assert.Equal("PrintBridge", service.ServiceName);
                Assert.EndsWith("PrintBridge-Server.exe", service.ExecutablePath);
            },
            s => Assert.Equal("PrintBridge", Assert.IsType<RegisterEventSource>(s).Source),
            s =>
            {
                var setting = Assert.IsType<EnsureDword>(s);
                Assert.Equal(@"SOFTWARE\PrintBridge", setting.KeyPath);
                Assert.Equal("SetDefaultPrinter", setting.ValueName);
                Assert.Equal(1, setting.DefaultValue);
            },
            s =>
            {
                var entry = Assert.IsType<RegisterUninstallEntry>(s);
                Assert.Equal("PrintBridge Server", entry.DisplayName);
                Assert.EndsWith("PrintBridge-Server.exe", entry.ExecutablePath);
            });
    }

    [Fact]
    public void Plan_skips_feature_step_when_already_enabled()
    {
        var steps = ServerInstallPlan.ForInstall(Options(xpsEnabled: true));

        Assert.DoesNotContain(steps, s => s is EnableXpsFeature);
        Assert.IsType<AddSpoolPort>(steps[3]);
        Assert.Equal(9, steps.Count);
    }

    [Fact]
    public void Default_printer_setting_can_default_to_off()
    {
        var setting = Assert.Single(ServerInstallPlan.ForInstall(Options(setDefault: false)).OfType<EnsureDword>());

        Assert.Equal(0, setting.DefaultValue);
    }

    [Fact]
    public void Uninstall_plan_reverses_the_install()
    {
        var steps = ServerInstallPlan.ForUninstall(Options());

        Assert.Collection(steps,
            s => Assert.IsType<RemoveSetting>(s),
            s => Assert.IsType<RemoveEventSource>(s),
            s => Assert.IsType<RemoveService>(s),
            s => Assert.IsType<RemovePrinter>(s),   // the printer before its port: a port in use cannot be deleted
            s => Assert.IsType<RemovePort>(s),
            s => Assert.Equal(Options().BufferDirectory, Assert.IsType<RemoveDirectory>(s).Path),
            s => Assert.Equal(Path.Combine(Options().InstallDirectory, "PrintBridge-Server.exe"), Assert.IsType<RemoveFile>(s).Path),
            s => Assert.Equal(Options().InstallDirectory, Assert.IsType<RemoveDirectoryIfEmpty>(s).Path),
            s => Assert.Equal("PrintBridge Server", Assert.IsType<RemoveUninstallEntry>(s).Key)); // last, so a failed uninstall can be retried
    }

    [Fact]
    public void Uninstall_plan_mentions_no_ScanBridge_or_foreign_product_names()
    {
        string[] foreign = { "ScanBridge", "RemoteBridge", "RemoteScanner" };

        foreach (InstallStep step in ServerInstallPlan.ForUninstall(Options()))
        {
            Assert.False(string.IsNullOrWhiteSpace(step.Target));
            foreach (string name in foreign)
                Assert.DoesNotContain(name, step.Target, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("PrintBridge", step.Target);
        }

        // The same holds for the install, since an install may also replace what it finds.
        foreach (InstallStep step in ServerInstallPlan.ForInstall(Options()))
        {
            foreach (string name in foreign)
                Assert.DoesNotContain(name, step.Target, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Uninstall_plan_never_removes_the_log_folder_or_the_feature()
    {
        var steps = ServerInstallPlan.ForUninstall(Options());

        Assert.DoesNotContain(steps, s => s is EnableXpsFeature);
        Assert.DoesNotContain(steps, s => s.Target.Contains("logs", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(PrintStatus.Received, false)]
    [InlineData(PrintStatus.Printed, false)]
    [InlineData(PrintStatus.PrinterNotFound, true)]
    [InlineData(PrintStatus.PrinterError, true)]
    [InlineData(PrintStatus.InvalidDocument, true)]
    [InlineData(PrintStatus.Cancelled, true)]
    [InlineData(PrintStatus.TooLarge, true)]
    public void Only_final_failures_reach_the_event_log(PrintStatus status, bool failure)
    {
        var written = new List<string>();
        var reporter = new FinalResultReporter(Serilog.Core.Logger.None, written.Add);

        reporter.Report(new PrintResultMessage(7, status, 0, "out of paper"));

        Assert.Equal(failure, FinalResultReporter.IsFailure(status));
        Assert.Equal(failure ? 1 : 0, written.Count);
        if (failure) Assert.Contains("out of paper", written[0]);
    }

    private sealed class Capture : Serilog.Core.ILogEventSink
    {
        public List<Serilog.Events.LogEvent> Events { get; } = new();
        public void Emit(Serilog.Events.LogEvent logEvent) => Events.Add(logEvent);
    }

    [Fact]
    public void Event_log_failure_is_survived_and_recorded_in_the_log()
    {
        var sink = new Capture();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        var reporter = new FinalResultReporter(log,
            _ => throw new System.Security.SecurityException("source not registered"));

        reporter.Report(new PrintResultMessage(7, PrintStatus.PrinterError, 0, "offline"));

        Assert.Contains(sink.Events, e => e.Level == Serilog.Events.LogEventLevel.Error);
        Assert.Contains(sink.Events, e => e.Level == Serilog.Events.LogEventLevel.Warning
            && e.RenderMessage().Contains("source not registered"));
    }

    [Theory]
    [InlineData(@"C:\Tools", @"C:\Tools\PrintBridge")]
    [InlineData(@"C:\Tools\", @"C:\Tools\PrintBridge")]
    [InlineData(@"C:\Program Files\PrintBridge", @"C:\Program Files\PrintBridge")]
    [InlineData(@"C:\Program Files\printbridge\", @"C:\Program Files\printbridge")]
    public void Install_folder_always_has_the_PrintBridge_leaf(string chosen, string expected)
    {
        Assert.Equal(expected, ServerInstallPlan.NormalizeInstallDirectory(chosen));
    }

    [Fact]
    public void Plans_act_only_on_the_PrintBridge_folder_for_an_arbitrary_chosen_folder()
    {
        var o = new InstallOptions(@"C:\Tools", "C", Path.Combine("C", "spool"), true);

        var install = Assert.Single(ServerInstallPlan.ForInstall(o).OfType<InstallService>());
        Assert.EndsWith(@"\PrintBridge", install.InstallDirectory);

        var uninstall = ServerInstallPlan.ForUninstall(o);
        Assert.Equal(@"C:\Tools\PrintBridge", Assert.Single(uninstall.OfType<RemoveDirectoryIfEmpty>()).Path);
        // No step removes an install folder recursively, so nothing else in it can be deleted.
        Assert.Single(uninstall.OfType<RemoveDirectory>());
        Assert.Equal(o.BufferDirectory, uninstall.OfType<RemoveDirectory>().Single().Path);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void Default_printer_setting_defaults_to_on(object? value, bool expected) =>
        Assert.Equal(expected, DefaultPrinter.IsEnabled(value));
}
