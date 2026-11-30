using System.Runtime.Versioning;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>
/// Holds job bytes between the spooler and the PC, one uniquely named file per captured job.
///
/// The directory is SYSTEM and Administrators only, with no read access for Users: unlike the
/// install directory, this one holds other people's documents. Files are deleted when the PC has
/// the job or the job fails, and whatever is left over is swept at service start.
///
/// File names are the spooler job id plus a GUID. Spooler ids can repeat (the spooler restarts and
/// counts from the start again) while an older job with that id is still waiting for its PC, and a
/// name built from the id alone would let the new job overwrite, then delete, the old one's file.
/// Callers therefore keep the returned path (<see cref="CapturedJob.BufferPath"/>) and delete by it.
/// </summary>
public sealed class JobBuffer
{
    private readonly string _directory;

    /// <param name="directory">Created if missing.</param>
    /// <param name="harden">
    /// Applies the ACL. Production passes nothing and gets <see cref="SecureDirectory.HardenForSystemOnly"/>;
    /// it exists only so tests on a machine that cannot set owners can skip it.
    /// </param>
    public JobBuffer(string directory, Action<string>? harden = null)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        (harden ?? DefaultHarden)(directory);
    }

    [SupportedOSPlatform("windows")]
    private static void DefaultHarden(string path) => SecureDirectory.HardenForSystemOnly(path);

    /// <summary>Creates a new, uniquely named file for a job and returns a stream to write its bytes to.</summary>
    /// <param name="path">The file's full path: what <see cref="CapturedJob.BufferPath"/> must carry and <see cref="Delete"/> takes.</param>
    public Stream CreateFor(uint jobId, out string path)
    {
        path = Path.Combine(_directory, $"{jobId}-{Guid.NewGuid():N}.spool");
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
    }

    /// <summary>Deletes one buffered file by the path <see cref="CreateFor"/> returned. Anything outside the buffer directory is ignored.</summary>
    public void Delete(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        string full = Path.GetFullPath(path);
        string root = Path.GetFullPath(_directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            PrintLog.Logger.Warning("Refusing to delete a file outside the job buffer");
            return;
        }

        try { File.Delete(full); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PrintLog.Logger.Warning(ex, "Could not delete a buffered job file");
        }
    }

    /// <summary>Deletes every file in the directory. Called once at service start, before capture begins.</summary>
    public void Sweep()
    {
        foreach (string file in Directory.EnumerateFiles(_directory))
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PrintLog.Logger.Warning(ex, "Could not sweep {File}", Path.GetFileName(file));
            }
        }
    }
}
