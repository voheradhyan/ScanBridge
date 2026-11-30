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

        string path;
        await using (Stream s = buffer.CreateFor(42, out path))
            await s.WriteAsync(new byte[] { 1, 2, 3 });

        Assert.Equal(3, new FileInfo(path).Length);

        buffer.Delete(path);
        Assert.False(File.Exists(path));

        buffer.Delete(path); // already gone: not an error
    }

    [Fact]
    public async Task Two_jobs_with_the_same_spooler_id_get_separate_files_and_deleting_one_leaves_the_other()
    {
        JobBuffer buffer = NewBuffer();

        string first, second;
        await using (Stream a = buffer.CreateFor(7, out first)) await a.WriteAsync(new byte[] { 1 });
        await using (Stream b = buffer.CreateFor(7, out second)) await b.WriteAsync(new byte[] { 2, 2 });

        Assert.NotEqual(first, second);
        Assert.Equal(new byte[] { 1 }, await File.ReadAllBytesAsync(first));

        buffer.Delete(second);

        Assert.True(File.Exists(first));
        Assert.Equal(new byte[] { 1 }, await File.ReadAllBytesAsync(first));
    }

    [Fact]
    public void Delete_ignores_a_path_outside_the_buffer_directory()
    {
        JobBuffer buffer = NewBuffer();
        string outside = Path.Combine(Path.GetTempPath(), "pb-outside-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(outside, "keep");
        try
        {
            buffer.Delete(outside);
            Assert.True(File.Exists(outside));
        }
        finally { File.Delete(outside); }
    }
}
