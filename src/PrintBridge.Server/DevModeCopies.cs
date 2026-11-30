namespace PrintBridge.Server;

/// <summary>
/// The copy count out of a job's DEVMODEW bytes, without declaring the whole structure.
///
/// Layout (bytes): dmDeviceName 0..63 (32 WCHAR), dmSpecVersion 64, dmDriverVersion 66, dmSize 68,
/// dmDriverExtra 70, dmFields 72 (DWORD), then the print union: dmOrientation 76, dmPaperSize 78,
/// dmPaperLength 80, dmPaperWidth 82, dmScale 84, dmCopies 86.
///
/// dmCopies is meaningful only when the DM_COPIES bit of dmFields is set, and only if dmSize says the
/// structure is long enough to contain it. Without both checks a stale or short DEVMODE gives a
/// garbage count, and because the PC multiplies this by its own copies (the rule), a wrong number
/// here prints the wrong number of pages. When the application already rendered the copies into the
/// document it leaves DM_COPIES clear or dmCopies at 1, so this returns 1 and nothing is doubled.
/// </summary>
public static class DevModeCopies
{
    public const uint DM_COPIES = 0x00000100;
    private const int SizeOffset = 68;
    private const int FieldsOffset = 72;
    private const int CopiesOffset = 86;
    private const int MinimumSize = CopiesOffset + sizeof(short);

    /// <returns>At least 1.</returns>
    public static int Read(ReadOnlySpan<byte> devMode)
    {
        if (devMode.Length < MinimumSize) return 1;

        ushort declaredSize = BitConverter.ToUInt16(devMode.Slice(SizeOffset, 2));
        if (declaredSize < MinimumSize) return 1;

        uint fields = BitConverter.ToUInt32(devMode.Slice(FieldsOffset, 4));
        if ((fields & DM_COPIES) == 0) return 1;

        short copies = BitConverter.ToInt16(devMode.Slice(CopiesOffset, 2));
        return copies < 1 ? 1 : copies;
    }
}
