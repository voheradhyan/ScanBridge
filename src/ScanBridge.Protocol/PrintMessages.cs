namespace ScanBridge.Protocol;

// Print protocol. The server spools a document from a remote application and streams it to
// the PC, which prints it on a local printer. Layouts follow the same rules as Messages.cs:
// little-endian fixed fields, u16 length-prefixed strings, u32 length-prefixed blobs.

/// <summary>Starts a print job. <paramref name="TotalBytes"/> is -1 when the server does not know the size up front.</summary>
public sealed record PrintJobBeginMessage(
    uint JobId,
    string DocumentName,
    DocumentFormat Format,
    long TotalBytes,
    int Copies) : IMessage
{
    public MessageType Type => MessageType.PrintJobBegin;

    public void Write(PayloadWriter w)
    {
        w.WriteUInt32(JobId);
        w.WriteString(DocumentName);
        w.WriteByte((byte)Format);
        w.WriteInt64(TotalBytes);
        w.WriteInt32(Copies);
    }

    public static PrintJobBeginMessage Read(ref PayloadReader r) => new(
        r.ReadUInt32(), r.ReadString(), (DocumentFormat)r.ReadByte(), r.ReadInt64(), r.ReadInt32());
}

/// <summary>
/// One chunk of document bytes. Sized so a chunk plus its fixed fields fits one frame: the
/// blob's own u32 length prefix is one of the fixed fields, so the budget is
/// <c>Wire.MaxPayload - 16</c>.
/// </summary>
public sealed record PrintJobDataMessage(uint JobId, long Offset, byte[] Data) : IMessage
{
    public MessageType Type => MessageType.PrintJobData;

    public void Write(PayloadWriter w)
    {
        w.WriteUInt32(JobId);
        w.WriteInt64(Offset);
        w.WriteBlob(Data);
    }

    public static PrintJobDataMessage Read(ref PayloadReader r) => new(
        r.ReadUInt32(), r.ReadInt64(), r.ReadBlob());
}

/// <summary>Ends a job. The CRC covers the whole document so the PC can detect a damaged transfer before printing.</summary>
public sealed record PrintJobEndMessage(uint JobId, uint Crc32) : IMessage
{
    public MessageType Type => MessageType.PrintJobEnd;

    public void Write(PayloadWriter w)
    {
        w.WriteUInt32(JobId);
        w.WriteUInt32(Crc32);
    }

    public static PrintJobEndMessage Read(ref PayloadReader r) => new(r.ReadUInt32(), r.ReadUInt32());
}

public sealed record PrintJobCancelMessage(uint JobId) : IMessage
{
    public MessageType Type => MessageType.PrintJobCancel;
    public void Write(PayloadWriter w) => w.WriteUInt32(JobId);
    public static PrintJobCancelMessage Read(ref PayloadReader r) => new(r.ReadUInt32());
}

/// <summary>Status from the PC for a job. The PC sends one with <see cref="PrintStatus.Received"/> after the end, and a later one with the final outcome.</summary>
public sealed record PrintResultMessage(uint JobId, PrintStatus Status, int PagesPrinted, string Message) : IMessage
{
    public MessageType Type => MessageType.PrintResult;

    public void Write(PayloadWriter w)
    {
        w.WriteUInt32(JobId);
        w.WriteByte((byte)Status);
        w.WriteInt32(PagesPrinted);
        w.WriteString(Message);
    }

    public static PrintResultMessage Read(ref PayloadReader r) => new(
        r.ReadUInt32(), (PrintStatus)r.ReadByte(), r.ReadInt32(), r.ReadString());
}

/// <summary>Reports the printer the PC will print to and whether it is reachable, so the session can show it.</summary>
public sealed record PrintTargetInfoMessage(string PrinterName, bool Online) : IMessage
{
    public MessageType Type => MessageType.PrintTargetInfo;

    public void Write(PayloadWriter w)
    {
        w.WriteString(PrinterName);
        w.WriteBool(Online);
    }

    public static PrintTargetInfoMessage Read(ref PayloadReader r) => new(r.ReadString(), r.ReadBool());
}
