using PrintBridge.Core;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

/// <summary>Review finding I6: spot the old direct-connection firewall rule after migration. Pure; runs on any OS.</summary>
public sealed class LegacyFirewallRuleTests
{
    private const string NewPath = @"C:\Users\jo\AppData\Local\Programs\RemoteBridge\RemoteBridge-Client.exe";

    private static string Output(string program) => $"""

        Rule Name:                            ScanBridge (direct connection)
        ----------------------------------------------------------------------
        Enabled:                              Yes
        Direction:                            In
        Program:                              {program}
        LocalPort:                            47214
        Action:                               Allow
        """;

    [Fact]
    public void A_rule_for_the_old_program_is_stale() =>
        Assert.True(LegacyFirewallRule.IsStale(0,
            Output(@"C:\Users\jo\AppData\Local\Programs\ScanBridge\ScanBridge.Client.exe"), NewPath));

    [Fact]
    public void A_rule_for_the_new_program_is_fine_whatever_the_case() =>
        Assert.False(LegacyFirewallRule.IsStale(0, Output(NewPath.ToUpperInvariant()), NewPath));

    [Fact]
    public void No_rule_means_nothing_to_say() =>
        Assert.False(LegacyFirewallRule.IsStale(1, "No rules match the specified criteria.", NewPath));

    [Fact]
    public void Unexpected_output_says_nothing() =>
        Assert.False(LegacyFirewallRule.IsStale(0, "", NewPath));

    [Fact]
    public void The_note_names_the_script_and_the_admin_requirement()
    {
        Assert.Contains("ALLOW-DIRECT-CONNECTION.bat", LegacyFirewallRule.Note);
        Assert.Contains("administrator", LegacyFirewallRule.Note);
    }
}
