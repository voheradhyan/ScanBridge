using ScanBridge.Protocol;

namespace ScanBridge.Common;

/// <summary>
/// The names a product owns on a machine: its folder, registry key, add-in, event source,
/// payload prefix and DPAPI description, plus its wire names.
///
/// Deliberately has no process-wide setter. One PC process hosts both products, so a global
/// "current product" would make whichever started last win. Code that must name its product is
/// handed an identity (see <see cref="ProductPaths"/>, <see cref="ProductSecrets"/>,
/// <see cref="AddInRegistration"/>); the older statics keep meaning ScanBridge.
/// </summary>
public sealed record ProductIdentity
{
    public required ProtocolNames Protocol { get; init; }
    public required string FolderName { get; init; }
    public required string RegistryKeyPath { get; init; }
    public required string AddInName { get; init; }
    public required string EventLogSource { get; init; }
    public required string PayloadPrefix { get; init; }
    public required string DpapiDescription { get; init; }

    public static ProductIdentity ScanBridge { get; } = For(ProtocolNames.ScanBridge);

    public static ProductIdentity PrintBridge { get; } = For(ProtocolNames.PrintBridge);

    private static ProductIdentity For(ProtocolNames names) => new()
    {
        Protocol = names,
        FolderName = names.Product,
        RegistryKeyPath = $@"Software\{names.Product}",
        AddInName = names.Product,
        EventLogSource = names.Product,
        PayloadPrefix = $"{names.Product}.Payload.",
        DpapiDescription = names.Product,
    };
}
