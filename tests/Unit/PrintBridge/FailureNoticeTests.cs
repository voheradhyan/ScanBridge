using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

public sealed class FailureNoticeTests
{
    [Fact]
    public void The_message_names_the_document_and_the_reason()
    {
        string text = FailureNotice.Message("Quarterly report.xlsx", "PrintBridge: your PC is not connected");

        Assert.Contains("\"Quarterly report.xlsx\"", text);
        Assert.Contains("PrintBridge: your PC is not connected", text);
    }

    [Fact]
    public void A_missing_name_still_reads_naturally() =>
        Assert.StartsWith("PrintBridge could not print your document.", FailureNotice.Message("  ", "x"));

    [Fact]
    public void A_very_long_name_is_shortened()
    {
        string text = FailureNotice.Message(new string('a', 500), "x");

        Assert.True(text.Length < 200);
    }
}
