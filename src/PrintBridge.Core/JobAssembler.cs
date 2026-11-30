using ScanBridge.Protocol;

namespace PrintBridge.Core;

/// <summary>
/// Reassembles one print job from its Begin/Data/End messages on the PC. Jobs stay in memory
/// until they pass <c>memoryLimit</c>, then move to a uniquely named temp file inside
/// <c>spillDirectory</c> so a huge document cannot exhaust the PC's RAM. Restricting that
/// directory to the current user is the caller's job (Windows ACLs are deliberately not
/// touched here so the logic stays testable on any OS). Never logs document content.
/// </summary>
public sealed class JobAssembler : IDisposable
{
    private const string SpillPrefix = "job-";
    private const string SpillSuffix = ".part";

    private readonly PrintJobBeginMessage _begin;
    private readonly string _spillDirectory;
    private readonly long _memoryLimit;
    private Stream _stream = new MemoryStream();
    private string? _spillPath;
    private long _received;
    private uint _crc = Crc32.Seed;
    private bool _completed;
    private bool _disposed;

    public JobAssembler(PrintJobBeginMessage begin, string spillDirectory, long memoryLimit = 256L * 1024 * 1024)
    {
        _begin = begin ?? throw new ArgumentNullException(nameof(begin));
        _spillDirectory = spillDirectory ?? throw new ArgumentNullException(nameof(spillDirectory));
        _memoryLimit = memoryLimit;
    }

    public bool Spilled => _spillPath != null;

    public void Append(PrintJobDataMessage d)
    {
        ThrowIfUnusable();
        if (d.JobId != _begin.JobId)
            throw new ProtocolException($"Data for job {d.JobId} delivered to job {_begin.JobId}.");
        if (d.Offset != _received)
            throw new ProtocolException($"Unexpected offset {d.Offset} for job {_begin.JobId}; expected {_received}.");

        if (_spillPath == null && _received + d.Data.Length > _memoryLimit)
            Spill();

        _stream.Write(d.Data, 0, d.Data.Length);
        _crc = Crc32.Append(_crc, d.Data);
        _received += d.Data.Length;
    }

    /// <summary>Verifies size and CRC and returns the whole document, positioned at 0. The assembler owns the stream.</summary>
    public Stream Complete(PrintJobEndMessage end)
    {
        ThrowIfUnusable();
        if (end.JobId != _begin.JobId)
            throw new ProtocolException($"End for job {end.JobId} delivered to job {_begin.JobId}.");

        if (_begin.TotalBytes >= 0 && _received != _begin.TotalBytes)
        {
            Abort();
            throw new ProtocolException($"Job {_begin.JobId} received {_received} bytes, expected {_begin.TotalBytes}.");
        }
        if (Crc32.Finish(_crc) != end.Crc32)
        {
            Abort();
            throw new ProtocolException($"Job {_begin.JobId} failed its CRC check.");
        }

        _stream.Flush();
        _stream.Position = 0;
        _completed = true;
        return _stream;
    }

    /// <summary>Drops everything received so far, including any spill file.</summary>
    public void Abort()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
        DeleteSpill();
    }

    public void Dispose() => Abort();

    /// <summary>Removes spill files a crashed process left behind. Call at startup, before any job runs.</summary>
    public static void SweepSpillDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, SpillPrefix + "*" + SpillSuffix))
        {
            try { File.Delete(file); }
            catch (IOException) { } // still held by a live process; the next sweep gets it
            catch (UnauthorizedAccessException) { }
        }
    }

    private void Spill()
    {
        Directory.CreateDirectory(_spillDirectory);
        _spillPath = Path.Combine(_spillDirectory, $"{SpillPrefix}{_begin.JobId}-{Guid.NewGuid():N}{SpillSuffix}");
        var file = new FileStream(_spillPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920);
        try
        {
            _stream.Position = 0;
            _stream.CopyTo(file);
        }
        catch
        {
            file.Dispose();
            DeleteSpill();
            throw;
        }
        _stream.Dispose();
        _stream = file;
    }

    private void DeleteSpill()
    {
        if (_spillPath == null) return;
        try { File.Delete(_spillPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        _spillPath = null;
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completed) throw new InvalidOperationException("Job already completed.");
    }
}
