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
/// matches. Controller ruling R10: anything other than exactly one printing job FAILS CLOSED:
/// the bytes are discarded, the buffer is deleted, an event-log entry is written, and the job is
/// failed if a single one can be named. Nothing is guessed, because a wrong guess prints one
/// user's document on another user's PC. If the spike shows that two users printing at once
/// lands here, switch to route 2 (a port monitor that is told the job id directly).
///
/// OWNER'S SPIKE MUST ALSO VERIFY: owner resolution (ruling R11). The spooler does not give a
/// job's security descriptor, so JOB_INFO_2.pUserName is matched against the users logged on to
/// this server (WTS sessions + session tokens, see <see cref="OwnerResolver"/>). Exactly one
/// distinct SID must match, otherwise fail closed. Check what form pUserName takes for local,
/// domain and Entra-joined users.
///
/// OWNER'S SPIKE MUST ALSO VERIFY: pMachineName for a job printed locally in an RDP session (ruling R15
/// rejects anything but empty or \\<this machine>, so a different local form would fail every job).
///
/// JOB_INFO_2 has no session id, so <see cref="CapturedJob.SessionId"/> is always null and the
/// router chooses the owner's most recently active session.
///
/// Windows only; not unit-tested. The job-choice rule is <see cref="SpoolJobPicker"/>, which is.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SpoolCapture : ISpoolSource
{
    public const string PipeName = "PrintBridge.Spool";

    private readonly JobBuffer _buffer;
    private readonly IEventSink _events;
    private readonly ISpoolerJobControl _spooler;
    private readonly string _printerName;
    private readonly HashSet<uint> _captured = new();
    private readonly object _capturedLock = new();

    public SpoolCapture(
        JobBuffer buffer, IEventSink events, ISpoolerJobControl spooler,
        string printerName = SpoolerJobControl.PrinterName)
    {
        _buffer = buffer;
        _events = events;
        _spooler = spooler;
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
        // A pipe instance must always exist, or the spooler sees "file not found" and fails the
        // job. So the next instance is created before the current connection is handled.
        NamedPipeServerStream? pending = null;
        try
        {
            // FirstPipeInstance: if anything else already holds this pipe name (a user who grabbed it while
            // the service was down), creating it fails and we stop rather than serve alongside it.
            try { pending = CreatePipe(firstInstance: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PrintLog.Logger.Fatal(ex, "The spool pipe {Pipe} already exists and is not ours; refusing to serve it.", PipeName);
                try { _events.CaptureFailed(null, $"the spool pipe {PipeName} is already in use by another process; the PrintBridge service is stopping"); }
                catch (Exception sinkEx) { PrintLog.Logger.Warning(sinkEx, "Event sink threw"); }
                throw new InvalidOperationException($"The spool pipe {PipeName} is already in use by another process.", ex);
            }
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream current = pending;
                await current.WaitForConnectionAsync(ct).ConfigureAwait(false);
                pending = CreatePipe();

                // The spooler writes one job per connection and starts the next only when this
                // one closes, so handling it inline keeps identification unambiguous.
                await HandleConnectionAsync(current, output, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            pending?.Dispose();
            output.TryComplete();
        }
    }

    private static NamedPipeServerStream CreatePipe(bool firstInstance = false)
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
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            inBufferSize: 65536, outBufferSize: 0, security);
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, ChannelWriter<CapturedJob> output, CancellationToken ct)
    {
        uint? bufferedId = null;
        string? bufferedPath = null;
        bool handedOff = false;
        try
        {
            using (pipe)
            {
                Identification id = IdentifyPrintingJob();
                if (id.Job is null)
                {
                    FailClosed(id);
                    await DrainAsync(pipe, ct).ConfigureAwait(false);
                    return;
                }

                Winspool.JobSnapshot job = id.Job;
                bufferedId = job.JobId;

                long length;
                await using (Stream file = _buffer.CreateFor(job.JobId, out string path))
                {
                    bufferedPath = path;
                    await pipe.CopyToAsync(file, 81920, ct).ConfigureAwait(false);
                    await file.FlushAsync(ct).ConfigureAwait(false);
                    length = file.Length;
                }

                await output.WriteAsync(new CapturedJob(
                    job.JobId, id.Owner!, SessionId: null, job.Document, job.Copies,
                    bufferedPath, length), ct).ConfigureAwait(false);
                handedOff = true;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            PrintLog.Logger.Error(ex, "Capturing a spool job failed");
            if (bufferedId is uint failed) SafeFail(failed, "PrintBridge: the server could not capture the job");
        }
        finally
        {
            // Cancelled, failed or dropped before the queue owned it: no file may be left behind.
            if (!handedOff && bufferedPath is not null) _buffer.Delete(bufferedPath);
        }
    }

    private void FailClosed(Identification id)
    {
        string reason = id.Reason;
        PrintLog.Logger.Warning("Spool connection refused: {Reason}", reason);

        try { _events.CaptureFailed(id.JobId, reason); }
        catch (Exception ex) { PrintLog.Logger.Warning(ex, "Event sink threw"); }

        if (id.JobId is uint jobId) SafeFail(jobId, id.FailText);
    }

    private void SafeFail(uint jobId, string text)
    {
        try { _spooler.Fail(jobId, text); }
        catch (Exception ex) { PrintLog.Logger.Warning(ex, "Could not fail job {JobId}", jobId); }
    }

    private static async Task DrainAsync(Stream pipe, CancellationToken ct) =>
        await pipe.CopyToAsync(Stream.Null, 81920, ct).ConfigureAwait(false);

    /// <summary>The result of <see cref="IdentifyPrintingJob"/>: a job with a known owner, or why not.</summary>
    private sealed record Identification(
        Winspool.JobSnapshot? Job, SecurityIdentifier? Owner, uint? JobId, string Reason,
        string FailText = "PrintBridge: the server could not tell whose job this is");

    /// <summary>
    /// THE PART THE SPIKE MUST VERIFY. Picks the job this connection belongs to, or refuses.
    /// </summary>
    private Identification IdentifyPrintingJob()
    {
        IntPtr printer;
        List<Winspool.JobSnapshot> all;
        try
        {
            printer = Winspool.Open(_printerName, Winspool.PRINTER_ACCESS_USE);
            try { all = Winspool.EnumJobsLevel2(printer); }
            finally { Winspool.Close(printer); }
        }
        catch (Exception ex)
        {
            PrintLog.Logger.Error(ex, "Could not read the spooler queue");
            return new Identification(null, null, null, $"could not read the spooler queue on {_printerName}");
        }

        lock (_capturedLock)
        {
            // Ids no longer queued can be forgotten; the set stays as small as the queue.
            _captured.IntersectWith(all.Select(j => j.JobId));

            PickOutcome outcome = SpoolJobPicker.Choose(
                all.Select(j => (j.JobId, j.Status)), _captured, out uint jobId, out IReadOnlyList<uint> candidates);

            switch (outcome)
            {
                case PickOutcome.None:
                    return new Identification(null, null, null, $"no job is printing on {_printerName}");

                case PickOutcome.Ambiguous:
                    // Ids only; no document names in logs.
                    return new Identification(null, null, null,
                        $"{candidates.Count} jobs are printing on {_printerName} ({string.Join(",", candidates)}); not guessing");
            }

            Winspool.JobSnapshot job = all.First(j => j.JobId == jobId);

            // Only jobs submitted on this server. A network submission names its user by a bare account
            // name too, which could match a different person logged on here (ruling R15). Fail closed.
            if (!JobOrigin.IsLocal(job.MachineName, Environment.MachineName))
                return new Identification(null, null, jobId,
                    $"job {jobId} was not submitted on this server (machine name {job.MachineName})",
                    "PrintBridge: only jobs printed on this server are accepted");

            SecurityIdentifier? owner;
            try { owner = OwnerResolver.Resolve(job.UserName, WtsSessions.LoggedOn()); }
            catch (Exception ex)
            {
                PrintLog.Logger.Error(ex, "Could not list logged-on users");
                owner = null;
            }

            if (owner is null)
                return new Identification(null, null, jobId,
                    $"job {jobId}: the submitting user does not match exactly one logged-on user");

            _captured.Add(jobId);
            return new Identification(job, owner, jobId, "");
        }
    }
}
