using PrintBridge.Core;
using ScanBridge.Protocol;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

public sealed class JobAssemblerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-asm-" + Guid.NewGuid().ToString("N"));

    public JobAssemblerTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static byte[] Bytes(int n)
    {
        var b = new byte[n];
        new Random(42).NextBytes(b);
        return b;
    }

    private static PrintJobBeginMessage Begin(int total) =>
        new(1, "doc.xps", DocumentFormat.Xps, total, 1);

    private static void Feed(JobAssembler a, byte[] data, int chunk)
    {
        for (int off = 0; off < data.Length; off += chunk)
            a.Append(new PrintJobDataMessage(1, off, data[off..Math.Min(off + chunk, data.Length)]));
    }

    private static byte[] ReadAll(Stream s)
    {
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private string[] Files() => Directory.GetFiles(_dir);

    [Fact]
    public void Small_job_stays_in_memory()
    {
        var data = Bytes(500);
        using var a = new JobAssembler(Begin(data.Length), _dir, 1024);
        Feed(a, data, 100);
        var s = a.Complete(new PrintJobEndMessage(1, Crc32.Compute(data)));

        Assert.False(a.Spilled);
        Assert.Equal(0, s.Position);
        Assert.Equal(data, ReadAll(s));
        Assert.Empty(Files());
    }

    [Fact]
    public void Job_over_limit_spills_to_disk_and_is_identical()
    {
        var data = Bytes(10 * 1024);
        using var a = new JobAssembler(Begin(data.Length), _dir, 1024);
        Feed(a, data, 700);
        var s = a.Complete(new PrintJobEndMessage(1, Crc32.Compute(data)));

        Assert.True(a.Spilled);
        Assert.Single(Files());
        Assert.Equal(0, s.Position);
        Assert.Equal(data, ReadAll(s));
    }

    [Fact]
    public void Out_of_order_offset_throws()
    {
        using var a = new JobAssembler(Begin(-1), _dir);
        a.Append(new PrintJobDataMessage(1, 0, new byte[10]));
        Assert.Throws<ProtocolException>(() => a.Append(new PrintJobDataMessage(1, 20, new byte[10])));
    }

    [Fact]
    public void Bad_crc_throws_and_deletes_spill()
    {
        var data = Bytes(4096);
        using var a = new JobAssembler(Begin(data.Length), _dir, 1024);
        Feed(a, data, 512);
        Assert.True(a.Spilled);
        Assert.Single(Files());

        Assert.Throws<ProtocolException>(() => a.Complete(new PrintJobEndMessage(1, Crc32.Compute(data) ^ 1)));
        Assert.Empty(Files());
    }

    [Fact]
    public void Abort_mid_job_deletes_spill()
    {
        var data = Bytes(4096);
        using var a = new JobAssembler(Begin(data.Length), _dir, 1024);
        Feed(a, data[..3000], 512);
        Assert.True(a.Spilled);
        Assert.Single(Files());

        a.Abort();
        Assert.Empty(Files());
    }

    [Fact]
    public void Dispose_after_complete_deletes_spill()
    {
        var data = Bytes(4096);
        var a = new JobAssembler(Begin(data.Length), _dir, 1024);
        Feed(a, data, 512);
        a.Complete(new PrintJobEndMessage(1, Crc32.Compute(data)));
        Assert.Single(Files());

        a.Dispose();
        Assert.Empty(Files());
    }

    [Fact]
    public void Sweep_removes_leftovers()
    {
        File.WriteAllText(Path.Combine(_dir, "job-9-abc.part"), "x");
        File.WriteAllText(Path.Combine(_dir, "job-10-def.part"), "x");
        File.WriteAllText(Path.Combine(_dir, "keep.txt"), "x");

        JobAssembler.SweepSpillDirectory(_dir);

        Assert.Equal(new[] { Path.Combine(_dir, "keep.txt") }, Files());
        JobAssembler.SweepSpillDirectory(Path.Combine(_dir, "missing")); // must not throw
    }
}
