using System.Runtime.Versioning;
using ScanBridge.Common;
using ScanBridge.Protocol;
using ScanBridge.Rdp;

namespace PrintBridge.SessionAgent;

/// <summary>
/// The print session agent. Runs once per RDP session, as the logged-on user, started as
/// <c>PrintBridge-Server.exe --session-agent</c>. It serves the per-session pipe the service
/// pushes jobs into, and keeps the PrintBridge virtual channel to the PC open, reconnecting when
/// the RDP session drops and comes back.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SessionAgentMain
{
    public static async Task<int> RunAsync(string[] args)
    {
        Log.Initialize("printsessionagent");
        var log = Log.Logger;
        try
        {
            uint sessionId = RdpSessionInfo.CurrentSessionId;
            if (sessionId == 0)
            {
                log.Error("Refusing to run in session 0. This agent must run inside the user's session.");
                return 2;
            }

            var secrets = new ProductSecrets(ProductIdentity.PrintBridge);
            byte[] key = secrets.GetOrCreateSessionSecret(sessionId);
            var owner = SecurePipe.CurrentUserSid();
            string pipeName = ProtocolNames.PrintBridge.SessionPipeName(owner.Value, sessionId);

            using var shutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => shutdown.Cancel();

            JobSender? current = null;
            Task pipe = JobPipeServer.ServeAsync(pipeName, owner, () => Volatile.Read(ref current), shutdown.Token);
            Task link = KeepLinkAsync(sessionId, key, s => Volatile.Write(ref current, s), log, shutdown.Token);

            await Task.WhenAny(pipe, link).ConfigureAwait(false);
            shutdown.Cancel();
            try { await Task.WhenAll(pipe, link).ConfigureAwait(false); } catch (OperationCanceledException) { }

            secrets.ClearSession(sessionId);
            return 0;
        }
        catch (Exception ex)
        {
            log.Fatal(ex, "Print session agent terminated unexpectedly.");
            return 1;
        }
        finally
        {
            Log.Shutdown();
        }
    }

    private static async Task KeepLinkAsync(
        uint sessionId, byte[] key, Action<JobSender?> publish, Serilog.ILogger log, CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var dvc = WtsVirtualChannel.Open(ProtocolNames.PrintBridge.DvcChannelName);
                await using var channel = new FrameChannel(dvc.Stream, ownsStream: false);
                channel.Start();

                await AgentHandshake.ConnectAsync(channel, key, sessionId, Environment.MachineName, ct)
                    .ConfigureAwait(false);

                using var flow = new FlowController();
                var sender = new JobSender(channel, flow);
                sender.FinalResult += r =>
                {
                    // The PC's final outcome for a job the server already counted as delivered.
                    // Sizes and ids only; a failure also goes where an administrator will look.
                    if (r.Status == PrintStatus.Printed)
                        log.Information("Job {JobId} printed ({Pages} pages).", r.JobId, r.PagesPrinted);
                    else
                        log.Error("Job {JobId} did not print: {Status} {Message}", r.JobId, r.Status, r.Message);
                };

                publish(sender);
                backoff = TimeSpan.FromSeconds(1);
                log.Information("Print channel to the PC is up for session {Session}.", sessionId);
                await sender.Closed.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.Warning("Print channel unavailable ({Reason}); retrying in {Delay}.", ex.Message, backoff);
            }
            finally
            {
                publish(null);
            }

            try { await Task.Delay(backoff, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }
    }
}
