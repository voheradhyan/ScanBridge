using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>
/// Spec §6.2 route 1: the PrintBridge printer's port is a standard Local Port named
/// <c>\\.\pipe\PrintBridge.Spool</c>. This serves that pipe, and for every connection writes the
/// bytes the spooler sends into the <see cref="JobBuffer"/>.
///
/// OWNER'S SPIKE MUST VERIFY: identifying the job. The pipe carries bytes only, so on each
/// connection we ask the spooler (EnumJobs level 2 on the PrintBridge printer) for the job in
/// JOB_STATUS_PRINTING. The spooler feeds a port one job at a time, so normally exactly one
/// matches. If none or several match we log it and take the largest job id that is printing and
/// not yet captured, which is a guess. If the spike shows that two users printing at once ever
/// gets this wrong, switch to route 2 (a port monitor that is told the job id directly).
///
/// JOB_INFO_2 has no session id, so <see cref="CapturedJob.SessionId"/> is always null and the
/// router chooses the owner's most recently active session.
///
/// Windows only; not unit-tested. Everything downstream is tested through the interfaces.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SpoolCapture : ISpoolSource
{
    public const string PipeName = "PrintBridge.Spool";

    private readonly JobBuffer _buffer;
    private readonly string _printerName;
    private readonly HashSet<uint> _captured = new();
    private readonly object _capturedLock = new();

    public SpoolCapture(JobBuffer buffer, string printerName = SpoolerJobControl.PrinterName)
    {
        _buffer = buffer;
        _printerName = printerName;
    }

    public async IAsyncEnumerable<CapturedJob> JobsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<CapturedJob>();
        Task acceptLoop = Task.Run(() => AcceptLoopAsync(channel.Writer, ct), CancellationToken.None);

        try
        {
            await foreach (CapturedJob job in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return job;
        }
        finally
        {
            channel.Writer.TryComplete();
            try { await acceptLoop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    private async Task AcceptLoopAsync(ChannelWriter<CapturedJob> output, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream pipe = CreatePipe();
                try
                {
                    await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }

                // The spooler writes one job per connection and moves on to the next only when
                // this one closes, so handling it inline keeps identification unambiguous.
                await HandleConnectionAsync(pipe, output, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            output.TryComplete();
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        // Only the spooler (SYSTEM) talks to this pipe. Remote clients are rejected by default.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            inBufferSize: 65536, outBufferSize: 0, security);
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, ChannelWriter<CapturedJob> output, CancellationToken ct)
    {
        uint? jobId = null;
        try
        {
            using (pipe)
            {
                Winspool.JobSnapshot? job = IdentifyPrintingJob();
                if (job is null)
                {
                    Log.Logger.Warning("Spool pipe connection with no printing job on {Printer}; discarding its bytes", _printerName);
                    await DrainAsync(pipe, ct).ConfigureAwait(false);
                    return;
                }

                jobId = job.JobId;
                long length;
                await using (Stream file = _buffer.CreateFor(job.JobId))
                {
                    await pipe.CopyToAsync(file, 81920, ct).ConfigureAwait(false);
                    await file.FlushAsync(ct).ConfigureAwait(false);
                    length = file.Length;
                }

                SecurityIdentifier? owner = ResolveOwner(job.UserName);
                if (owner is null)
                {
                    Log.Logger.Warning("Job {JobId}: could not resolve owner; dropping it", job.JobId);
                    _buffer.Delete(job.JobId);
                    return;
                }

                await output.WriteAsync(new CapturedJob(
                    job.JobId, owner, SessionId: null, job.Document, job.Copies,
                    _buffer.PathFor(job.JobId), length), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "Capturing a spool job failed");
            if (jobId is uint id) _buffer.Delete(id);
        }
    }

    private static async Task DrainAsync(Stream pipe, CancellationToken ct)
    {
        await pipe.CopyToAsync(Stream.Null, 81920, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// THE PART THE SPIKE MUST VERIFY. Picks the job this connection belongs to.
    /// </summary>
    private Winspool.JobSnapshot? IdentifyPrintingJob()
    {
        IntPtr printer = Winspool.Open(_printerName, Winspool.PRINTER_ACCESS_USE);
        try
        {
            List<Winspool.JobSnapshot> printing;
            lock (_capturedLock)
            {
                printing = Winspool.EnumJobsLevel2(printer)
                    .Where(j => (j.Status & Winspool.JOB_STATUS_PRINTING) != 0 && !_captured.Contains(j.JobId))
                    .ToList();
            }

            if (printing.Count == 0) return null;

            if (printing.Count > 1)
            {
                // Ids only; no document names in logs.
                Log.Logger.Warning("{Count} jobs printing on {Printer} ({Ids}); taking the largest id",
                    printing.Count, _printerName, string.Join(",", printing.Select(j => j.JobId)));
            }

            Winspool.JobSnapshot chosen = printing.MaxBy(j => j.JobId)!;
            lock (_capturedLock) _captured.Add(chosen.JobId);
            return chosen;
        }
        finally
        {
            Winspool.Close(printer);
        }
    }

    private static SecurityIdentifier? ResolveOwner(string userName)
    {
        try
        {
            return (SecurityIdentifier)new NTAccount(userName).Translate(typeof(SecurityIdentifier));
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }
}
