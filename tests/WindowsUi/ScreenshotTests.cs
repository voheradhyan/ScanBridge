using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PrintBridge.Core;
using ScanBridge.Agent;
using ScanBridge.Client;
using ScanBridge.Common;
using ScanBridge.Common.Ui;
using ScanBridge.Protocol;
using ScanBridge.Setup;
using Xunit;

namespace RemoteBridge.Tests.WindowsUi;

/// <summary>
/// Renders the suite windows to PNG (light and dark) so the look can be reviewed from CI, where
/// WPF actually runs. Nothing is compared: a pixel difference is a cosmetic matter for a human.
/// What does fail the test is a window that throws while it is built or rendered, which is a real
/// XAML or code-behind bug (a missing resource key, a wrong x:Name, a bad template).
///
/// Each window is shown far off screen (a never-shown window does not realise its templates and
/// renders as an empty background), the dispatcher is pumped until idle, and the content is drawn
/// into a bitmap at 96 dpi. The scanner enumeration that runs on Loaded is switched off.
/// The theme is forced through <see cref="ThemeManager.ForcedDark"/>; the registry is not read.
/// Output goes to SCREENSHOT_DIR, or "screenshots" beside the test binary.
/// </summary>
[Trait("Category", "Screenshots")]
[Trait("Platform", "Windows")]
public class ScreenshotTests
{
    [Fact]
    public void Render_the_suite_windows_in_both_themes()
    {
        string dir = Environment.GetEnvironmentVariable("SCREENSHOT_DIR") is { Length: > 0 } env
            ? env
            : Path.Combine(AppContext.BaseDirectory, "screenshots");
        Directory.CreateDirectory(dir);

        var failures = Sta.Run(() => RenderAll(dir));

        Assert.True(failures.Count == 0,
            "These windows threw while being built or rendered:" + Environment.NewLine +
            string.Join(Environment.NewLine, failures));
    }

    private static List<string> RenderAll(string dir)
    {
        var failures = new List<string>();

        // One Application for the whole run, on this thread. Pack URIs to the shared theme need it.
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        MainWindow.SkipInitialRefresh = true;
        AddRemovePrograms.VersionForTest = "1.1.0";
        try
        {
            foreach (bool dark in new[] { false, true })
            {
                string theme = dark ? "dark" : "light";
                ThemeManager.ForcedDark = dark;

                Capture(failures, dir, $"main-scan-{theme}", () => MainWindowFor(printTab: false));
                Capture(failures, dir, $"main-print-{theme}", () => MainWindowFor(printTab: true));
                // Busy: printing, and a remote session connected and using a scanner.
                if (!dark)
                    Capture(failures, dir, "main-print-active-light", () => MainWindowFor(printTab: true, busy: true));
                Capture(failures, dir, $"setup-suite-{theme}", SuiteSetup);
                Capture(failures, dir, $"scan-preview-{theme}", Preview);
            }
        }
        finally
        {
            ThemeManager.ForcedDark = null;
            MainWindow.SkipInitialRefresh = false;
            AddRemovePrograms.VersionForTest = null;
        }

        return failures;
    }

    /// <summary>
    /// Builds the window, shows it far off screen so its templates and bindings are really
    /// realised, waits for the dispatcher to go idle, and writes its content as a PNG.
    /// A solid-colour result means nothing was drawn and is reported as a failure.
    /// </summary>
    private static void Capture(List<string> failures, string dir, string name, Func<Window> build)
    {
        Window? window = null;
        try
        {
            window = build();

            // Real but invisible: no taskbar button, no focus steal, parked off every monitor.
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.Show();
            window.UpdateLayout();
            Pump();

            if (window.Content is not FrameworkElement root)
                throw new InvalidOperationException("The window has no content element.");

            int w = (int)Math.Ceiling(root.ActualWidth);
            int h = (int)Math.Ceiling(root.ActualHeight);
            if (w < 1 || h < 1)
                throw new InvalidOperationException($"The window content has no size ({w} x {h}).");

            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                // The window's own background (the content element has none of its own), then the
                // content on top of it.
                dc.DrawRectangle(window.Background, null, new Rect(0, 0, w, h));
                dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, w, h));
            }

            var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);

            if (IsSolidColour(bitmap))
                throw new InvalidOperationException("The render is a single solid colour: nothing was drawn.");

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using FileStream file = File.Create(Path.Combine(dir, name + ".png"));
            encoder.Save(file);
        }
        catch (Exception ex)
        {
            failures.Add($"{name}: {ex}");
        }
        finally
        {
            Release(window);
        }
    }

    /// <summary>Lets layout, template application and bindings finish before drawing.</summary>
    private static void Pump()
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private static bool IsSolidColour(BitmapSource bitmap)
    {
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        for (int i = 4; i < pixels.Length; i += 4)
        {
            if (pixels[i] != pixels[0] || pixels[i + 1] != pixels[1] || pixels[i + 2] != pixels[2]
                || pixels[i + 3] != pixels[3]) return false;
        }
        return true;
    }

    /// <summary>Closes a never-shown window so it stops listening for theme changes.</summary>
    private static void Release(Window? window)
    {
        try
        {
            if (window is MainWindow main) main.AllowExit();
            window?.Close();
        }
        catch (Exception)
        {
            // Cleanup only; the render result stands.
        }
    }

    // ------------------------------------------------------------------ the windows

    private static MainWindow MainWindowFor(bool printTab, bool busy = false)
    {
        var host = new AgentHost(new ScanHostRunner(), new byte[32]);
        MainPrintViewModel vm = BuildPrintViewModel(busy);
        if (busy) SimulateRemoteSession(host, "flatbed-1");

        var window = new MainWindow(host, new ScanHostRunner(), vm);
        window.ShowScannersForTest(new[]
        {
            Scanner("flatbed-1", "Office flatbed scanner", ScannerFeatures.Flatbed | ScannerFeatures.Color),
            Scanner("feeder-2", "Front desk document feeder",
                ScannerFeatures.Feeder | ScannerFeatures.Duplex | ScannerFeatures.Color),
        });

        window.Tabs.SelectedItem = printTab ? window.PrintTabItem : window.ScanTabItem;
        return window;
    }

    private static ScannerInfo Scanner(string id, string name, ScannerFeatures features) =>
        new(id, name, "Example", ScannerInterface.Twain, ScannerStatus.Ready, features, false);

    private static MainPrintViewModel BuildPrintViewModel(bool busy)
    {
        var recent = new RecentJobs();
        // Added oldest first; the list shows newest first.
        recent.Add(new RecentJob(DateTime.Now.AddMinutes(-42), "Quarterly report.pdf", "Office laser", 0,
            PrintStatus.Cancelled, "Cancelled."));
        recent.Add(new RecentJob(DateTime.Now.AddMinutes(-18), "Invoice 20418.docx", "Front desk label printer", 1,
            PrintStatus.PrinterError, "The printer reported a paper jam."));
        recent.Add(new RecentJob(DateTime.Now.AddMinutes(-3), "Delivery note.xlsx", "Office laser", 2,
            PrintStatus.Received, "Received."));
        recent.Add(new RecentJob(DateTime.Now.AddMinutes(-1), "Meeting agenda.docx", "Office laser", 1,
            PrintStatus.Printed, "Printed."));

        string config = Path.Combine(Path.GetTempPath(), "rb-shot-" + Guid.NewGuid().ToString("N") + ".json");
        return new MainPrintViewModel(new FakeCatalog(), config, new FakeActivity(busy ? 1 : 0), recent,
            (_, _, _) => Task.FromResult((PrintStatus.Printed, 1, "Printed.")));
    }

    /// <summary>The real suite server setup plan, so the screenshot cannot drift from the product.</summary>
    private static SetupWindow SuiteSetup() => new(RemoteBridge.ServerSetup.Program.BuildPlan());

    /// <summary>
    /// Makes the agent look as if a remote session is connected and has just used a scanner. The
    /// agent only learns this from a real link, so the private state is set directly; this exists
    /// for the picture and is test-only.
    /// </summary>
    private static void SimulateRemoteSession(AgentHost host, string scannerId)
    {
        const System.Reflection.BindingFlags Flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

        System.Reflection.FieldInfo Field(string name) =>
            typeof(AgentHost).GetField(name, Flags)
            ?? throw new InvalidOperationException($"AgentHost no longer has a field named {name}.");

        var links = (Dictionary<int, RemoteLink>)Field("_links").GetValue(host)!;
        links[1] = new RemoteLink(1, "WORKSTATION-07", DateTime.Now.AddMinutes(-12));

        var use = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>)
            Field("_remoteUse").GetValue(host)!;
        use[scannerId] = DateTime.Now;

        System.Reflection.FieldInfo count = typeof(AgentHost).GetField("<ConnectedLinks>k__BackingField", Flags)
            ?? throw new InvalidOperationException("AgentHost.ConnectedLinks has no backing field.");
        count.SetValue(host, 1);
    }

    private static ScanPreviewWindow Preview()
    {
        // A stand-in page: white paper with a few grey text lines, encoded as PNG.
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 600, 800));
            for (int i = 0; i < 18; i++)
                dc.DrawRectangle(Brushes.Gray, null, new Rect(60, 80 + i * 36, i % 5 == 4 ? 240 : 480, 10));
        }
        var rtb = new RenderTargetBitmap(600, 800, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return new ScanPreviewWindow(ms.ToArray(), "PNG", (int)ms.Length);
    }

    // ------------------------------------------------------------------ fakes

    private sealed class FakeCatalog : IPrinterCatalog
    {
        private static readonly LocalPrinter[] Printers =
        {
            new("Office laser", IsDefault: true, IsOnline: true),
            new("Front desk label printer", IsDefault: false, IsOnline: false),
            new("Microsoft Print to PDF", IsDefault: false, IsOnline: true),
        };

        public IReadOnlyList<LocalPrinter> List() => Printers;

        public PrinterOptions Capabilities(string name) => new(
            new[] { Duplex.OneSided, Duplex.LongEdge, Duplex.ShortEdge },
            Color: true,
            new[] { "A4", "Letter", "Legal" },
            new[] { ("auto", "Automatic"), ("tray1", "Tray 1"), ("manual", "Manual feed") },
            MaxCopies: 99);

        public string? WindowsDefault() => "Office laser";
    }

    private sealed class FakeActivity(int activeJobs) : IPrintActivity
    {
        public int ConnectedLinks => 1;
        public int ActiveJobs => activeJobs;
        public event Action? Changed { add { } remove { } }
    }
}
