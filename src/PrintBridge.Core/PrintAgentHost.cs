using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using ScanBridge.Common;
using ScanBridge.Protocol;
using Serilog;

namespace PrintBridge.Core;

/// <summary>
/// The PC end of PrintBridge, inside the suite app: serves the pipe the PrintBridge DVC plugin
/// (hosted in mstsc.exe) connects to, authenticates that plugin, and then runs a
/// <see cref="PcSession"/> over the same link for the server's frames.
///
/// Deliberately a close copy of ScanBridge.Agent.AgentHost's pipe and authentication code rather
/// than a shared base: that class is deployed and working, and the two products must stay free to
/// diverge. NOTE: the authentication code (AuthenticateAsync, VerifyAgainstTheStoredSecret,
/// CallerIsThisUser) is duplicated on purpose; a fix to it must go in ScanBridge.Agent.AgentHost too.
/// The differences are the product identity (pipe name, secret, labels all come from the
/// <see cref="ProductIdentity"/> passed in; there are no process-wide statics here, because one
/// process hosts both products) and what follows the handshake.
///
/// One connection per RDP session (each mstsc.exe loads its own plugin instance). A failure in the
/// print path is reported as a PrinterError for that job and never propagates to the scan agent.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PrintAgentHost : IPrintActivity, IAsyncDisposable
{
    private readonly ProductIdentity _id;
    private readonly Func<PrintJobBeginMessage, Stream, CancellationToken, Task<PrintResultMessage>> _print;
    private readonly RecentJobs _recent;
    private readonly Func<PrintTargetInfoMessage> _target;
    private readonly string _spillDirectory;
    private readonly Func<byte[]> _readStoredSecret;
    private readonly ILogger _log;

    /// <summary>Not readonly: adopted from the registry when that proves to be what peers use. See <see cref="VerifyAgainstTheStoredSecret"/>.</summary>
    private byte[] _secret;

    private readonly object _gate = new();
    private readonly List<FrameChannel> _live = new();
    private int _connectedLinks;
    private int _activeJobs;

    /// <param name="id">Must be the PrintBridge identity; names the pipe and supplies the secret.</param>
    /// <param name="print">Prints one assembled job. May throw; the host turns that into PrinterError.</param>
    /// <param name="target">The printer a job would go to now, sent to the server on connect and on <see cref="AnnounceTargetAsync"/>.</param>
    /// <param name="spillDirectory">Defaults to the user's own <c>PrintBridge\spool</c> folder.</param>
    /// <param name="secret">Test seam; defaults to this user's local key for the product.</param>
    /// <param name="storedSecret">Test seam for re-reading the registry copy of the key.</param>
    public PrintAgentHost(
        ProductIdentity id,
        Func<PrintJobBeginMessage, Stream, CancellationToken, Task<PrintResultMessage>> print,
        RecentJobs? recent = null,
        Func<PrintTargetInfoMessage>? target = null,
        string? spillDirectory = null,
        byte[]? secret = null,
        Func<byte[]>? storedSecret = null,
        ILogger? log = null)
    {
        _id = id ?? throw new ArgumentNullException(nameof(id));
        _print = print ?? throw new ArgumentNullException(nameof(print));
        _recent = recent ?? new RecentJobs();
        _target = target ?? (() => new PrintTargetInfoMessage(string.Empty, false));
        _spillDirectory = spillDirectory ?? SpillDirectoryFor(id);
        var secrets = new ProductSecrets(id);
        _readStoredSecret = storedSecret ?? secrets.GetOrCreateLocalSecret;
        _secret = secret ?? secrets.GetOrCreateLocalSecret();
        _log = log ?? PrintLog.Logger;
    }

    /// <summary>The job spill folder: inside the user's profile, so user-only by default.</summary>
    public static string SpillDirectoryFor(ProductIdentity id) =>
        Path.Combine(new ProductPaths(id).UserDataDirectory, "spool");

    public RecentJobs Recent => _recent;

    public event Action? Changed;

    public int ConnectedLinks { get { lock (_gate) return _connectedLinks; } }

    public int ActiveJobs { get { lock (_gate) return _activeJobs; } }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // Left over from a crash; nothing in them can be printed any more.
        try { JobAssembler.SweepSpillDirectory(_spillDirectory); }
        catch (Exception ex) { _log.Warning(ex, "Could not sweep the job spill folder."); }

        bool first = true;

        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = SecurePipe.Create(_id.Protocol.AgentPipeName, SecurePipe.CurrentUserSid(),
                                           maxInstances: 16, firstInstance: first);
                first = false;
            }
            catch (Exception ex)
            {
                // FILE_FLAG_FIRST_PIPE_INSTANCE failing means another copy already owns the name.
                _log.Fatal(ex, "Cannot create the {Pipe} pipe. Is another copy running?", _id.Protocol.AgentPipeName);
                throw;
            }

            try
            {
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            _ = Task.Run(() => ServeAsync(server, cancellationToken, server), CancellationToken.None);
        }
    }

    /// <summary>
    /// Sends the current target to every connected server, e.g. after the user picks another
    /// printer. A link that cannot be written to is ignored; it is closing anyway.
    /// </summary>
    public async Task AnnounceTargetAsync(CancellationToken ct)
    {
        FrameChannel[] channels;
        lock (_gate) channels = _live.ToArray();

        PrintTargetInfoMessage info = _target();
        foreach (FrameChannel channel in channels)
        {
            try { await channel.SendAsync(info, 0, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    /// <summary>Test and pipe entry point. <paramref name="pipe"/> is null for in-memory links.</summary>
    internal async Task ServeAsync(Stream link, CancellationToken cancellationToken, NamedPipeServerStream? pipe = null)
    {
        var channel = new FrameChannel(link, ownsStream: true);
        bool counted = false;

        try
        {
            channel.Start();

            if (await AuthenticateAsync(channel, pipe, cancellationToken).ConfigureAwait(false) is null)
            {
                _log.Warning("Rejected a PrintBridge link: authentication failed.");
                return;
            }

            // The server's agent now speaks on the same link. Capability check only (ruling R12).
            if (!await PcSession.AcceptAsync(channel, Environment.MachineName, cancellationToken).ConfigureAwait(false))
            {
                _log.Warning("Rejected a PrintBridge link: the server's handshake was not acceptable.");
                return;
            }

            var session = new PcSession(channel, PrintGuardedAsync, _spillDirectory, _recent,
                                        printerName: () => _target().PrinterName);

            lock (_gate) { _live.Add(channel); _connectedLinks++; }
            counted = true;
            Changed?.Invoke();
            _log.Information("PrintBridge link established. Active links: {Count}.", ConnectedLinks);

            // Tell the server which printer a job would reach, so it can fail fast without one.
            try { await channel.SendAsync(_target(), 0, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }

            await session.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "PrintBridge link ended unexpectedly.");
        }
        finally
        {
            await channel.DisposeAsync().ConfigureAwait(false);

            if (counted)
            {
                lock (_gate) { _live.Remove(channel); if (_connectedLinks > 0) _connectedLinks--; }
                Changed?.Invoke();
                _log.Information("PrintBridge link closed. Active links: {Count}.", ConnectedLinks);
            }
        }
    }

    /// <summary>
    /// Runs one job through the print delegate, counting it as active and containing whatever it
    /// throws. PcSession would also catch, but this logs the type (never the content) and keeps
    /// the containment here, in the one place that wraps code the scan agent must not depend on.
    /// </summary>
    private async Task<PrintResultMessage> PrintGuardedAsync(
        PrintJobBeginMessage begin, Stream document, CancellationToken ct)
    {
        lock (_gate) _activeJobs++;
        Changed?.Invoke();
        try
        {
            return await _print(begin, document, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw; // PcSession reports Cancelled
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Job {JobId}: the print path failed ({Type}).", begin.JobId, ex.GetType().Name);
            return new PrintResultMessage(begin.JobId, PrintStatus.PrinterError, 0, "Printing failed: " + ex.Message);
        }
        finally
        {
            lock (_gate) _activeJobs--;
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Second chance for a failed MAC: check it against the key the registry holds now, and adopt
    /// that key if it verifies. Same reasoning, and same safety, as ScanBridge's AgentHost: the
    /// registry is what every peer reads, and the peer still has to produce a valid MAC with it.
    /// </summary>
    private bool VerifyAgainstTheStoredSecret(byte[] peerNonce, byte[] ourNonce, byte[] presented)
    {
        byte[] stored;
        try { stored = _readStoredSecret(); }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not re-read the shared secret while checking a link.");
            return false;
        }

        if (CryptographicOperations.FixedTimeEquals(stored, _secret)) return false;

        byte[] expected = ChannelAuth.ComputeMac(stored, true, _id.Protocol, peerNonce, ourNonce, 0);
        if (!ChannelAuth.Verify(expected, presented)) return false;

        _log.Warning(
            "The shared secret in the registry ({Stored}) is not the one loaded at startup ({Loaded}), " +
            "and the peer is using the stored one. Adopting it.",
            SecretStore.Fingerprint(stored), SecretStore.Fingerprint(_secret));
        _secret = stored;
        return true;
    }

    /// <summary>
    /// Confirms the caller is this same Windows user by asking the pipe. The pipe's DACL already
    /// admits only that user and LocalSystem; this states that guarantee rather than inferring it.
    /// </summary>
    private bool CallerIsThisUser(NamedPipeServerStream pipe)
    {
        try
        {
            string? ours = WindowsIdentity.GetCurrent().User?.Value;
            string? theirs = null;
            pipe.RunAsClient(() => theirs = WindowsIdentity.GetCurrent().User?.Value);
            return ours is not null && theirs is not null &&
                   string.Equals(ours, theirs, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not establish who opened the pipe; refusing the link.");
            return false;
        }
    }

    /// <summary>
    /// Verifies the DVC plugin holds this user's PrintBridge secret: Hello, HelloAck with our
    /// nonce, Authenticate (MAC over both nonces, session id 0), AuthResult. Returns the peer's
    /// machine name, or null when the link was refused.
    /// </summary>
    internal async Task<string?> AuthenticateAsync(
        FrameChannel channel, NamedPipeServerStream? pipe, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        Frame? helloFrame = await channel.ReadAsync(timeout.Token).ConfigureAwait(false);
        if (helloFrame is not { Type: MessageType.Hello } hello) return null;

        HelloMessage peer = DecodeHello(hello);
        if (peer.ProtocolVersion != Wire.Version)
        {
            await channel.SendAsync(
                new AuthResultMessage(AuthStatus.VersionMismatch, $"This agent speaks protocol v{Wire.Version}."),
                hello.StreamId, timeout.Token).ConfigureAwait(false);
            return null;
        }

        byte[] nonce = ChannelAuth.NewNonce();
        await channel.SendAsync(
            new HelloAckMessage(Wire.Version, PeerRole.LocalAgent, Environment.MachineName, nonce,
                                PeerCapabilities.FlowControl | PeerCapabilities.Cancellation),
            hello.StreamId, timeout.Token).ConfigureAwait(false);

        Frame? authFrame = await channel.ReadAsync(timeout.Token).ConfigureAwait(false);
        if (authFrame is not { Type: MessageType.Authenticate } auth) return null;

        // Session id is 0 on this hop: scoped by the user's DPAPI key and the pipe ACL.
        byte[] presented = DecodeAuthenticate(auth).Mac;
        byte[] expected = ChannelAuth.ComputeMac(_secret, true, _id.Protocol, peer.Nonce, nonce, 0);
        bool ok = ChannelAuth.Verify(expected, presented);

        if (!ok) ok = VerifyAgainstTheStoredSecret(peer.Nonce, nonce, presented);

        if (!ok && pipe is not null && CallerIsThisUser(pipe))
        {
            // Key disagrees but the caller is provably this user, which is all the key stood in
            // for on this hop. Accept, and say so plainly.
            _log.Warning("The shared secret does not match (this host holds key {Key}) but the caller is " +
                         "this same Windows user and the pipe only admits that user; accepting the link.",
                         SecretStore.Fingerprint(_secret));
            ok = true;
        }

        if (!ok)
            _log.Warning("Rejecting a link: the shared secret does not match and the caller is not this " +
                         "Windows user. This host is using key {Key}.", SecretStore.Fingerprint(_secret));

        await channel.SendAsync(
            new AuthResultMessage(ok ? AuthStatus.Ok : AuthStatus.BadCredentials,
                                  ok ? string.Empty : "Shared secret mismatch."),
            hello.StreamId, timeout.Token).ConfigureAwait(false);

        return ok ? peer.MachineName : null;
    }

    // PayloadReader is a ref struct and cannot live across an await.
    private static HelloMessage DecodeHello(Frame frame)
    {
        var reader = frame.Reader();
        return HelloMessage.Read(ref reader);
    }

    private static AuthenticateMessage DecodeAuthenticate(Frame frame)
    {
        var reader = frame.Reader();
        return AuthenticateMessage.Read(ref reader);
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate) _live.Clear();
        return ValueTask.CompletedTask;
    }
}
