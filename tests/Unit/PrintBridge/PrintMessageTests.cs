using ScanBridge.Protocol;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

/// <summary>
/// Byte-level round trips for the print protocol messages (0x50-0x55). The values are pinned
/// because the wire numbers are the contract with the PC side; renumbering one is a silent
/// protocol break.
/// </summary>
public class PrintMessageTests
{
    private static PayloadReader ReaderFor(PayloadWriter w) => new(w.ToArray());

    [Fact]
    public void PrintJobBegin_round_trips()
    {
        var original = new PrintJobBeginMessage(7, "Quarterly report.xps", DocumentFormat.Xps, 123_456L, 3);

        var w = new PayloadWriter();
        original.Write(w);
        var r = ReaderFor(w);
        var back = PrintJobBeginMessage.Read(ref r);

        Assert.Equal(original, back);
        Assert.Equal(0, r.Remaining);
    }

    [Fact]
    public void PrintJobBegin_round_trips_unknown_length()
    {
        var original = new PrintJobBeginMessage(8, "Pdf job", DocumentFormat.Pdf, -1L, 1);

        var w = new PayloadWriter();
        original.Write(w);
        var r = ReaderFor(w);

        Assert.Equal(original, PrintJobBeginMessage.Read(ref r));
    }

    [Fact]
    public void PrintJobData_round_trips()
    {
        byte[] data = [1, 2, 3, 4, 5];
        var original = new PrintJobDataMessage(9, 4096L, data);

        var w = new PayloadWriter();
        original.Write(w);
        var r = ReaderFor(w);
        var back = PrintJobDataMessage.Read(ref r);

        Assert.Equal(original.JobId, back.JobId);
        Assert.Equal(original.Offset, back.Offset);
        Assert.Equal(original.Data, back.Data);
        Assert.Equal(0, r.Remaining);
    }

    [Fact]
    public void PrintJobData_with_max_payload_fits_one_frame()
    {
        // JobId (4) + Offset (8) + blob length prefix (4) are the fixed fields.
        byte[] data = new byte[Wire.MaxPayload - 16];
        var message = new PrintJobDataMessage(1, 0L, data);

        var w = new PayloadWriter();
        message.Write(w);
        byte[] frame = FrameCodec.Encode(MessageType.PrintJobData, 1, w);

        Assert.True(frame.Length <= Wire.MaxFrameSize);

        var r = new PayloadReader(new ReadOnlySpan<byte>(frame, Wire.HeaderSize, frame.Length - Wire.HeaderSize));
        Assert.Equal(data.Length, PrintJobDataMessage.Read(ref r).Data.Length);
    }

    [Fact]
    public void PrintJobEnd_round_trips()
    {
        var original = new PrintJobEndMessage(10, 0xDEADBEEF);

        var w = new PayloadWriter();
        original.Write(w);
        var r = ReaderFor(w);

        Assert.Equal(original, PrintJobEndMessage.Read(ref r));
    }

    [Fact]
    public void PrintJobCancel_round_trips()
    {
        var original = new PrintJobCancelMessage(11);

        var w = new PayloadWriter();
        original.Write(w);
        var r = ReaderFor(w);

        Assert.Equal(original, PrintJobCancelMessage.Read(ref r));
    }

    [Fact]
    public void PrintResult_round_trips()
    {
        var original = new PrintResultMessage(12, PrintStatus.PrinterNotFound, 0, "PrintBridge: printer not found");

        var w = new PayloadWriter();
        original.Write(w);
        var r = ReaderFor(w);
        var back = PrintResultMessage.Read(ref r);

        Assert.Equal(original, back);
        Assert.Equal(0, r.Remaining);
    }

    [Fact]
    public void PrintTargetInfo_round_trips()
    {
        var original = new PrintTargetInfoMessage("Front Office Laser", true);

        var w = new PayloadWriter();
        original.Write(w);
        var r = ReaderFor(w);

        Assert.Equal(original, PrintTargetInfoMessage.Read(ref r));
    }

    [Fact]
    public void PrintMessage_type_values_are_pinned()
    {
        Assert.Equal(0x50, (int)MessageType.PrintJobBegin);
        Assert.Equal(0x51, (int)MessageType.PrintJobData);
        Assert.Equal(0x52, (int)MessageType.PrintJobEnd);
        Assert.Equal(0x53, (int)MessageType.PrintJobCancel);
        Assert.Equal(0x54, (int)MessageType.PrintResult);
        Assert.Equal(0x55, (int)MessageType.PrintTargetInfo);
    }
}
