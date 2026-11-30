using RemoteBridge.ServerSetup;
using Xunit;

namespace ScanBridge.Tests.Unit;

public sealed class SuiteSetupPlanTests
{
    [Fact]
    public void Default_installs_both()
    {
        var plan = SuiteSetupPlan.For(scan: true, print: true, uninstall: false);

        Assert.Equal(
            new[] { ("ScanBridge-Server.exe", "--install"), ("PrintBridge-Server.exe", "--install") },
            plan);
    }

    [Fact]
    public void Scan_only_never_touches_print()
    {
        var plan = SuiteSetupPlan.For(scan: true, print: false, uninstall: false);

        Assert.Equal(new[] { ("ScanBridge-Server.exe", "--install") }, plan);
        Assert.DoesNotContain(plan, s => s.Exe.Contains("PrintBridge"));
    }

    [Fact]
    public void Uninstall_runs_both_uninstalls()
    {
        var plan = SuiteSetupPlan.For(scan: true, print: true, uninstall: true);

        Assert.Equal(
            new[] { ("ScanBridge-Server.exe", "--uninstall"), ("PrintBridge-Server.exe", "--uninstall") },
            plan);
    }
}
