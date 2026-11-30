using ScanBridge.Protocol;

namespace PrintBridge.SessionAgent;

/// <summary>PayloadReader is a ref struct and cannot live in an async method; decoding goes through here.</summary>
internal static class Decode
{
    public delegate T Reader<T>(ref PayloadReader r);

    public static T Of<T>(Frame frame, Reader<T> read)
    {
        var reader = frame.Reader();
        return read(ref reader);
    }
}
