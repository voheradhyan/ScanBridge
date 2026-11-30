using System.Runtime.Versioning;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>
/// Holds job bytes between the spooler and the PC, one file per spooler job id.
///
/// The directory is SYSTEM and Administrators only, with no read access for Users: unlike the
/// install directory, this one holds other people's documents. Files are deleted when the PC has
/// the job or the job fails, and whatever is left over is swept at service start.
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

    public string PathFor(uint jobId) => Path.Combine(_directory, $"{jobId}.spool");

    /// <summary>Creates (or truncates) the file for a job and returns a stream to write its bytes to.</summary>
    public Stream CreateFor(uint jobId) =>
        new FileStream(PathFor(jobId), FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

    public void Delete(uint jobId)
    {
        try { File.Delete(PathFor(jobId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PrintLog.Logger.Warning(ex, "Could not delete buffered job {JobId}", jobId);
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
