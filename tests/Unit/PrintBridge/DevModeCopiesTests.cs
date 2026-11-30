using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

/// <summary>dmCopies is read only when DM_COPIES is set and dmSize covers it (review minor). Pure; runs on any OS.</summary>
public sealed class DevModeCopiesTests
{
    private static byte[] DevMode(uint fields, short copies, ushort size = 220)
    {
        var bytes = new byte[220];
        BitConverter.GetBytes(size).CopyTo(bytes, 68);
        BitConverter.GetBytes(fields).CopyTo(bytes, 72);
        BitConverter.GetBytes(copies).CopyTo(bytes, 86);
        return bytes;
    }

    [Fact]
    public void Copies_are_read_when_the_flag_is_set() => Assert.Equal(3, DevModeCopies.Read(DevMode(DevModeCopies.DM_COPIES, 3)));

    [Fact]
    public void Copies_are_ignored_when_the_flag_is_clear() => Assert.Equal(1, DevModeCopies.Read(DevMode(0, 5)));

    [Fact]
    public void A_flagged_count_below_one_means_one() => Assert.Equal(1, DevModeCopies.Read(DevMode(DevModeCopies.DM_COPIES, 0)));

    [Fact]
    public void A_devmode_too_short_to_hold_dmCopies_means_one() =>
        Assert.Equal(1, DevModeCopies.Read(DevMode(DevModeCopies.DM_COPIES, 4, size: 80)));

    [Fact]
    public void Too_few_bytes_means_one() => Assert.Equal(1, DevModeCopies.Read(new byte[10]));

    [Fact]
    public void Other_flags_do_not_count() => Assert.Equal(1, DevModeCopies.Read(DevMode(0x0001 | 0x0200, 4)));
}
