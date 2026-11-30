using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using PrintBridge.Core;
using ScanBridge.Common.Ui;
using ScanBridge.Protocol;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using ComboBox = System.Windows.Controls.ComboBox;
using SelectionChangedEventArgs = System.Windows.Controls.SelectionChangedEventArgs;
using TextChangedEventArgs = System.Windows.Controls.TextChangedEventArgs;
using UserControl = System.Windows.Controls.UserControl;

namespace ScanBridge.Client;

/// <summary>One entry in a dropdown: what the person reads, and the value it stands for.</summary>
internal sealed record Choice(string Label, object? Value);

/// <summary>One line of the recent-jobs list, already worded for display.</summary>
internal sealed record JobRow(string Glyph, Brush Brush, string Document, string Detail, string Result);

/// <summary>
/// The Print tab. A thin view over <see cref="MainPrintViewModel"/>: it renders what the view
/// model says and passes edits back, and holds no printing or settings logic of its own.
/// </summary>
[SupportedOSPlatform("windows")]
public partial class PrintTab : UserControl
{
    private MainPrintViewModel? _vm;
    private bool _updating;

    public PrintTab()
    {
        InitializeComponent();
        ThemeManager.Apply(Resources); // dark tokens when Windows apps are in dark mode
    }

    /// <summary>Attaches the view model. Called once by the main window, after construction.</summary>
    internal void Attach(MainPrintViewModel vm)
    {
        _vm = vm;
        vm.Changed += () => Dispatcher.BeginInvoke(new Action(Render));
        Render();
    }

    private Brush Themed(string key) => (Brush)(TryFindResource(key) ?? Brushes.Gray);

    // ------------------------------------------------------------ rendering

    private void Render()
    {
        if (_vm is null || _updating) return;
        _updating = true;
        try
        {
            RenderState(_vm);
            RenderPrinters(_vm);
            RenderSettings(_vm);
            RenderJobs(_vm);
        }
        finally
        {
            _updating = false;
        }
    }

    private void RenderState(MainPrintViewModel vm)
    {
        TrayState state = vm.State;
        StateText.Text = MainPrintViewModel.Describe(state);
        StateGlyph.Text = (string)FindResource(state switch
        {
            TrayState.Connected => "Glyph.Connected",
            TrayState.Printing => "Glyph.Print",
            TrayState.LastJobFailed => "Glyph.Error",
            _ => "Glyph.Info",
        });
        StateGlyph.Foreground = Themed(state switch
        {
            TrayState.Connected => "Rb.Ok",
            TrayState.LastJobFailed => "Rb.Danger",
            TrayState.Printing => "Rb.Accent",
            _ => "Rb.Muted",
        });
    }

    private void RenderPrinters(MainPrintViewModel vm)
    {
        string? def = vm.WindowsDefault;
        var choices = vm.Printers
            .Select(p => new Choice(
                p.Name + (def is not null && string.Equals(p.Name, def, StringComparison.OrdinalIgnoreCase)
                    ? " (Windows default)" : "") + (p.IsOnline ? "" : " (offline)"), p.Name))
            .ToList();

        PrinterBox.ItemsSource = choices;
        PrinterBox.SelectedItem = choices.FirstOrDefault(
            c => string.Equals((string?)c.Value, vm.SelectedPrinter, StringComparison.OrdinalIgnoreCase));
        PrinterBox.IsEnabled = !vm.FollowWindowsDefault && choices.Count > 0;
        FollowDefault.IsChecked = vm.FollowWindowsDefault;
        FollowDefault.IsEnabled = def is not null;

        if (choices.Count == 0)
        {
            PrinterGlyph.Text = (string)FindResource("Glyph.Warning");
            PrinterGlyph.Foreground = Themed("Rb.Warn");
            PrinterNote.Text = "No printers are installed on this PC. Add one in Windows Settings.";
        }
        else if (!vm.SelectedPrinterOnline)
        {
            PrinterGlyph.Text = (string)FindResource("Glyph.Warning");
            PrinterGlyph.Foreground = Themed("Rb.Warn");
            PrinterNote.Text = "This printer is offline. Jobs will fail until it is switched on.";
        }
        else
        {
            PrinterGlyph.Text = (string)FindResource("Glyph.Ok");
            PrinterGlyph.Foreground = Themed("Rb.Ok");
            PrinterNote.Text = "Ready.";
        }

        TestButton.IsEnabled = choices.Count > 0;
        SaveButton.IsEnabled = choices.Count > 0;
    }

    private void RenderSettings(MainPrintViewModel vm)
    {
        PrintSettings s = vm.Settings;
        PrinterOptions o = vm.Options;

        string copies = s.Copies.ToString(CultureInfo.InvariantCulture);
        if (CopiesBox.Text != copies) CopiesBox.Text = copies;

        var duplex = new List<Choice> { new("Printer default", Duplex.PrinterDefault) };
        foreach (Duplex d in o.Duplex.Distinct())
        {
            if (d == Duplex.PrinterDefault) continue;
            duplex.Add(new Choice(d switch
            {
                Duplex.OneSided => "One-sided",
                Duplex.LongEdge => "Two-sided, flip on long edge",
                _ => "Two-sided, flip on short edge",
            }, d));
        }
        Fill(DuplexBox, duplex, s.Duplex);
        SetVisible(vm.ShowDuplex, DuplexLabel, DuplexBox);

        Fill(ColorBox, new List<Choice>
        {
            new("Printer default", ColorMode.PrinterDefault),
            new("Colour", ColorMode.Color),
            new("Black and white", ColorMode.Monochrome),
        }, s.Color);
        SetVisible(vm.ShowColor, ColorLabel, ColorBox);

        var paper = new List<Choice> { new("As the document says", null) };
        paper.AddRange(o.PaperSizes.Select(p => new Choice(Humanise(p), p)));
        Fill(PaperBox, paper, s.PaperSize);
        SetVisible(vm.ShowPaperSize, PaperLabel, PaperBox);

        var bins = new List<Choice> { new("Automatic", null) };
        bins.AddRange(o.InputBins.Select(b => new Choice(b.Display, b.Id)));
        Fill(BinBox, bins, s.InputBin);
        SetVisible(vm.ShowInputBin, BinLabel, BinBox);

        Fill(OrientationBox, new List<Choice>
        {
            new("As the document says", OrientationOverride.AsDocument),
            new("Portrait", OrientationOverride.Portrait),
            new("Landscape", OrientationOverride.Landscape),
        }, s.Orientation);
    }

    private void RenderJobs(MainPrintViewModel vm)
    {
        var rows = vm.Recent.Items.Select(ToRow).ToList();
        JobsList.ItemsSource = rows;
        NoJobs.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private JobRow ToRow(RecentJob job)
    {
        bool failed = MainPrintViewModel.IsFailure(job.Status);
        bool cancelled = job.Status == PrintStatus.Cancelled;
        string result = job.Status switch
        {
            PrintStatus.Printed or PrintStatus.Received => "Printed",
            PrintStatus.PrinterNotFound => "Printer not found",
            PrintStatus.PrinterError => "Printer error",
            PrintStatus.InvalidDocument => "Could not read the document",
            PrintStatus.TooLarge => "Too large",
            PrintStatus.Cancelled => "Cancelled",
            _ => job.Status.ToString(),
        };

        string pages = job.Pages > 0 ? $"{job.Pages} page{(job.Pages == 1 ? "" : "s")}  ·  " : "";
        string detail = $"{job.When:HH:mm}  ·  {pages}{job.Printer}";
        if (failed && job.Message.Length > 0) detail += "  ·  " + job.Message;

        return new JobRow(
            (string)FindResource(failed ? "Glyph.Error" : cancelled ? "Glyph.Cancel" : "Glyph.Ok"),
            Themed(failed ? "Rb.Danger" : cancelled ? "Rb.Muted" : "Rb.Ok"),
            job.Document, detail, result);
    }

    private static void Fill(ComboBox box, List<Choice> choices, object? current)
    {
        box.ItemsSource = choices;
        box.SelectedItem = choices.FirstOrDefault(c => Equals(c.Value, current)) ?? choices[0];
    }

    private static void SetVisible(bool visible, params UIElement[] elements)
    {
        foreach (UIElement e in elements) e.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>"NorthAmericaLetter" becomes "North America Letter".</summary>
    private static string Humanise(string name) => Regex.Replace(name, "(?<=[a-z])(?=[A-Z0-9])", " ");

    // ------------------------------------------------------------ edits

    private void Edit(Func<PrintSettings, PrintSettings> change)
    {
        if (_vm is null || _updating) return;

        // The view model raises Changed from the setter; hold Render off so a control being typed
        // into is not rewritten underneath the person.
        _updating = true;
        try { _vm.Settings = change(_vm.Settings); }
        finally { _updating = false; }
        SaveNote.Text = "Unsaved changes";
    }

    private void OnPrinterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || _updating || PrinterBox.SelectedItem is not Choice { Value: string name }) return;
        _vm.SelectPrinter(name);
        SaveNote.Text = "Unsaved changes";
    }

    private void OnFollowDefaultClicked(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.SetFollowWindowsDefault(FollowDefault.IsChecked == true);
        SaveNote.Text = "Unsaved changes";
    }

    private void OnCopiesChanged(object sender, TextChangedEventArgs e)
    {
        if (_vm is null) return;
        if (int.TryParse(CopiesBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int copies)
            && copies >= 1 && copies <= Math.Max(1, _vm.Options.MaxCopies))
        {
            Edit(s => s with { Copies = copies });
        }
    }

    private void OnSettingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || _updating) return;

        Edit(s => s with
        {
            Duplex = Pick(DuplexBox, s.Duplex),
            Color = Pick(ColorBox, s.Color),
            PaperSize = PickText(PaperBox, s.PaperSize),
            InputBin = PickText(BinBox, s.InputBin),
            Orientation = Pick(OrientationBox, s.Orientation),
        });
    }

    private static T Pick<T>(ComboBox box, T fallback) where T : struct =>
        box.SelectedItem is Choice { Value: T value } ? value : fallback;

    private static string? PickText(ComboBox box, string? fallback) =>
        box.SelectedItem is Choice choice ? (string?)choice.Value : fallback;

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        try
        {
            _vm.Save();
            SaveNote.Text = "Saved";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveNote.Text = "Could not save: " + ex.Message;
        }
    }

    private async void OnTestPage(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;

        TestButton.IsEnabled = false;
        try
        {
            // The page is printed with what is on screen, saved or not: the point is to see it.
            await _vm.PrintTestPageAsync(CancellationToken.None).ConfigureAwait(true);
        }
        finally
        {
            TestButton.IsEnabled = _vm.Printers.Count > 0;
        }
    }
}
