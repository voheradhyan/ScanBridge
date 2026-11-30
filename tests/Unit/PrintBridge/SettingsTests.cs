using PrintBridge.Core;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

public sealed class SettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-settings-" + Guid.NewGuid().ToString("N"));

    public SettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string ConfigPath => Path.Combine(_dir, "config.json");

    [Fact]
    public void Save_then_Load_roundtrips_per_printer_settings()
    {
        var config = new PrintBridgeConfig { TargetPrinter = "Office" };
        config.PerPrinter["Office"] = new PrintSettings(Copies: 2, Duplex: Duplex.LongEdge, Color: ColorMode.Monochrome,
            PaperSize: "ISOA4", InputBin: "Tray 2", Orientation: OrientationOverride.Landscape);
        config.PerPrinter["Label"] = new PrintSettings(Duplex: Duplex.OneSided);

        SettingsStore.Save(config, ConfigPath);
        var loaded = SettingsStore.Load(ConfigPath);

        Assert.Equal("Office", loaded.TargetPrinter);
        Assert.Equal(config.PerPrinter["Office"], loaded.PerPrinter["Office"]);
        Assert.Equal(Duplex.OneSided, loaded.PerPrinter["Label"].Duplex);
        Assert.Equal(Duplex.LongEdge, SettingsStore.For(loaded, "Office").Duplex);
        Assert.False(File.Exists(ConfigPath + ".tmp"));
    }

    [Fact]
    public void For_returns_default_record_for_unknown_printer()
    {
        Assert.Equal(new PrintSettings(), SettingsStore.For(new PrintBridgeConfig(), "Nope"));
    }

    [Fact]
    public void Missing_file_loads_defaults()
    {
        var loaded = SettingsStore.Load(ConfigPath);
        Assert.Equal("", loaded.TargetPrinter);
        Assert.Empty(loaded.PerPrinter);
        Assert.True(loaded.StartWithWindows);
    }

    [Fact]
    public void Corrupt_file_loads_defaults_and_does_not_throw()
    {
        File.WriteAllText(ConfigPath, "{ this is not json");
        var loaded = SettingsStore.Load(ConfigPath);
        Assert.Equal("", loaded.TargetPrinter);
        Assert.Empty(loaded.PerPrinter);
    }

    [Fact]
    public void Resolve_uses_configured_when_installed() =>
        Assert.Equal(("Office", false), TargetResolver.Resolve("Office", new[] { "Office", "Other" }, "Other"));

    [Fact]
    public void Resolve_falls_back_to_windows_default_when_configured_printer_is_gone() =>
        Assert.Equal(("Other", true), TargetResolver.Resolve("Gone", new[] { "Other" }, "Other"));

    [Fact]
    public void Resolve_empty_configured_uses_windows_default() =>
        Assert.Equal(("Other", false), TargetResolver.Resolve("", new[] { "Office", "Other" }, "Other"));

    [Fact]
    public void Resolve_returns_null_when_no_printers_at_all() =>
        Assert.Equal(((string?)null, true), TargetResolver.Resolve("Gone", Array.Empty<string>(), null));
}
