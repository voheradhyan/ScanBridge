using System.Text.Json;
using System.Text.Json.Serialization;
using ScanBridge.Common;

namespace PrintBridge.Core;

/// <summary>Reads and writes the PrintBridge settings file (same conventions as AgentConfig).</summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static PrintBridgeConfig Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new PrintBridgeConfig();

            var config = JsonSerializer.Deserialize<PrintBridgeConfig>(File.ReadAllText(path), Options)
                         ?? new PrintBridgeConfig();

            // Deserialisation replaces the dictionary with a case-sensitive one.
            config.PerPrinter = new Dictionary<string, PrintSettings>(
                config.PerPrinter ?? new(), StringComparer.OrdinalIgnoreCase);
            return config;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A corrupt or unreadable file must not stop printing working.
            PrintLog.Logger.Warning(ex, "Could not read {Path}; using defaults.", path);
            return new PrintBridgeConfig();
        }
    }

    public static void Save(PrintBridgeConfig config, string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        // Written via a temporary file so a crash mid-write cannot leave a truncated file.
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(config, Options));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The settings for a printer, or the default record if it has no entry.</summary>
    public static PrintSettings For(PrintBridgeConfig config, string printer) =>
        config.PerPrinter.TryGetValue(printer, out var settings) ? settings : new PrintSettings();
}
