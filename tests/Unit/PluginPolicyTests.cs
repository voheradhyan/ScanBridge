using ScanBridge.Common;
using Xunit;

namespace ScanBridge.Tests.Unit;

public sealed class PluginPolicyTests
{
    private static readonly string[] Both = { "ScanBridge", "PrintBridge" };

    private static IReadOnlyDictionary<string, object?> Allow(string list) =>
        new Dictionary<string, object?> { ["AllowedAddIns"] = list };

    [Fact]
    public void Both_allowed_reports_nothing() =>
        Assert.Null(PluginRegistration.PolicyBlockReason(new[] { Allow("ScanBridge,PrintBridge") }, Both));

    [Fact]
    public void Only_ScanBridge_allowed_reports_PrintBridge()
    {
        string? reason = PluginRegistration.PolicyBlockReason(new[] { Allow("ScanBridge") }, Both);

        Assert.NotNull(reason);
        Assert.Contains("'PrintBridge'", reason);
        Assert.DoesNotContain("'ScanBridge'", reason);
    }

    [Fact]
    public void No_policy_reports_nothing()
    {
        Assert.Null(PluginRegistration.PolicyBlockReason(Array.Empty<IReadOnlyDictionary<string, object?>>(), Both));
        Assert.Null(PluginRegistration.PolicyBlockReason(new[] { Allow("") }, Both));
    }

    [Fact]
    public void Entries_match_exactly_not_as_substrings()
    {
        string? reason = PluginRegistration.PolicyBlockReason(new[] { Allow("MyScanBridge;MyPrintBridge") }, Both);

        Assert.Contains("'ScanBridge'", reason);
        Assert.Contains("'PrintBridge'", reason);
    }

    [Fact]
    public void DisableAddIns_blocks_everything()
    {
        var policy = new Dictionary<string, object?> { ["DisableAddIns"] = 1 };

        Assert.Contains("DisableAddIns", PluginRegistration.PolicyBlockReason(new[] { policy }, Both));
    }
}
