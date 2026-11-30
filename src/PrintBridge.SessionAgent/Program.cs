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
        // PrintBridge's own user log folder, not ScanBridge's.
        PrintLog.Initialize("printsessionagent");
        var log = PrintLog.Logger;
        try
        {
            uint sessionId = RdpSessionInfo.CurrentSessionId;
            if (sessionId == 0)
            {
                log.Error("Refusing to run in session 0. This agent must run inside the user's session.");
                return 2;
            }

            var owner = SecurePipe.CurrentUserSid();
            string pipeName = ProtocolNames.PrintBridge.SessionPipeName(owner.Value, sessionId);

            using var shutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => shutdown.Cancel();

            JobSender? current = null;
            Task pipe = JobPipeServer.ServeAsync(pipeName, owner, () => Volatile.Read(ref current), shutdown.Token);
            Task link = KeepLinkAsync(sessionId, s => Volatile.Write(ref current, s), log, shutdown.Token);

            await Task.WhenAny(pipe, link).ConfigureAwait(false);
            shutdown.Cancel();
            try { await Task.WhenAll(pipe, link).ConfigureAwait(false); } catch (OperationCanceledException) { }

            return 0;
        }
        catch (Exception ex)
        {
            log.Fatal(ex, "Print session agent terminated unexpectedly.");
            return 1;
        }
        finally
        {
            PrintLog.Shutdown();
        }
    }

    private static async Task KeepLinkAsync(
        uint sessionId, Action<JobSender?> publish, Serilog.ILogger log, CancellationToken ct)
    {
        var reporter = new FinalResultReporter(log);
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var dvc = WtsVirtualChannel.Open(ProtocolNames.PrintBridge.DvcChannelName);
                await using var channel = new FrameChannel(dvc.Stream, ownsStream: false);
                channel.Start();

                await AgentHandshake.ConnectAsync(channel, Environment.MachineName, ct)
                    .ConfigureAwait(false);

                using var flow = new FlowController();
                var sender = new JobSender(channel, flow);
                sender.FinalResult += reporter.Report;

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
