using System.ServiceProcess;
using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

/// <summary>The default printer is applied at logon only, not on reconnect or unlock. Pure; runs on any OS.</summary>
public sealed class DefaultPrinterTimingTests
{
    [Fact]
    public void Only_a_logon_applies_the_default_printer()
    {
        Assert.True(PrintService.AppliesDefaultPrinter(SessionChangeReason.SessionLogon));
        Assert.False(PrintService.AppliesDefaultPrinter(SessionChangeReason.RemoteConnect));
        Assert.False(PrintService.AppliesDefaultPrinter(SessionChangeReason.SessionUnlock));
        Assert.False(PrintService.AppliesDefaultPrinter(SessionChangeReason.RemoteDisconnect));
    }

    [Fact]
    public void The_agent_command_line_carries_the_switch_only_when_asked()
    {
        const string exe = @"C:\Program Files\PrintBridge\PrintBridge-Server.exe";

        Assert.Equal($"\"{exe}\" --session-agent", SessionLauncher.CommandLine(exe, setDefaultPrinter: false));
        Assert.Equal($"\"{exe}\" --session-agent --set-default-printer", SessionLauncher.CommandLine(exe, setDefaultPrinter: true));
    }
}
