using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridgeServer;

public sealed class JobBufferTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-buffer-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private JobBuffer NewBuffer() => new(_dir, harden: _ => { });

    [Fact]
    public void Buffer_directory_is_swept_on_start()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "7.spool"), "left over from a crash");
        File.WriteAllText(Path.Combine(_dir, "stray.tmp"), "x");

        NewBuffer().Sweep();

        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Hardening_is_applied_to_the_directory()
    {
        string? hardened = null;
        _ = new JobBuffer(_dir, harden: p => hardened = p);

        Assert.Equal(_dir, hardened);
        Assert.True(Directory.Exists(_dir));
    }

    [Fact]
    public async Task CreateFor_writes_a_file_and_Delete_removes_it()
    {
        JobBuffer buffer = NewBuffer();

        await using (Stream s = buffer.CreateFor(42))
            await s.WriteAsync(new byte[] { 1, 2, 3 });

        Assert.Equal(3, new FileInfo(buffer.PathFor(42)).Length);

        buffer.Delete(42);
        Assert.False(File.Exists(buffer.PathFor(42)));

        buffer.Delete(42); // already gone: not an error
    }
}
