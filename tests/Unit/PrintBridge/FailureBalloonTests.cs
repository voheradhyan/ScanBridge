using PrintBridge.Core;
using ScanBridge.Protocol;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

public sealed class FailureBalloonTests
{
    private static RecentJob Job(PrintStatus status, string doc = "Report.docx", string printer = "Office laser", string message = "Out of paper") =>
        new(DateTime.Now, doc, printer, 1, status, message);

    [Theory]
    [InlineData(PrintStatus.PrinterError)]
    [InlineData(PrintStatus.PrinterNotFound)]
    [InlineData(PrintStatus.InvalidDocument)]
    [InlineData(PrintStatus.TooLarge)]
    public void A_failed_job_gets_a_balloon_naming_document_printer_and_reason(PrintStatus status)
    {
        string text = FailureBalloon.TextFor(Job(status))!;

        Assert.Contains("\"Report.docx\"", text);
        Assert.Contains("Office laser", text);
        Assert.Contains("Out of paper", text);
    }

    [Theory]
    [InlineData(PrintStatus.Printed)]
    [InlineData(PrintStatus.Received)]
    [InlineData(PrintStatus.Cancelled)]
    public void A_job_that_did_not_fail_gets_no_balloon(PrintStatus status) =>
        Assert.Null(FailureBalloon.TextFor(Job(status)));

    [Fact]
    public void Missing_details_still_read_naturally()
    {
        string text = FailureBalloon.TextFor(Job(PrintStatus.PrinterError, doc: "", printer: "", message: ""))!;

        Assert.StartsWith("A document did not print:", text);
    }
}
