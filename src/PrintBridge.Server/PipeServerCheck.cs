using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PrintBridge.Server;

/// <summary>What the service learned about the process serving a session pipe.</summary>
/// <param name="ServerPid">The pipe server's process id, from GetNamedPipeServerProcessId.</param>
/// <param name="LaunchedAgentPid">The agent process the launcher started for that session, or null if it started none.</param>
/// <param name="TokenUserSid">The SID of the user of the server process's token, or null if it could not be read.</param>
/// <param name="ServerSessionId">The session the server process runs in, or null if it could not be read.</param>
public sealed record PipeServerFacts(uint ServerPid, int? LaunchedAgentPid, string? TokenUserSid, uint? ServerSessionId);

/// <summary>
/// The rule for who may receive a job from a session pipe. Pure, so it is unit-tested on any OS.
///
/// Pipe names are global and guessable (owner SID plus session id), so another user could create
/// the pipe first. The service must not hand a document to whoever answers: the process serving it
/// must be the agent the launcher started for that session, AND run as the job's owner, AND live in
/// that session. Either check alone would do against today's attack; both is cheap and means a flaw
/// in one (a recycled pid, a token that could not be read) does not open the other.
/// </summary>
public static class PipeServerPolicy
{
    /// <returns>null when the server is acceptable, otherwise why it is refused (no document content in it).</returns>
    public static string? Refusal(PipeServerFacts facts, string ownerSid, uint sessionId)
    {
        if (facts.LaunchedAgentPid is not int launched)
            return "no print agent was started for this session";
        if (facts.ServerPid != (uint)launched)
            return $"the pipe is served by process {facts.ServerPid}, not the print agent {launched}";
        if (facts.TokenUserSid is null)
            return "the pipe server's user could not be read";
        if (!string.Equals(facts.TokenUserSid, ownerSid, StringComparison.OrdinalIgnoreCase))
            return "the pipe server does not run as the job's owner";
        if (facts.ServerSessionId != sessionId)
            return "the pipe server is not in the owner's session";
        return null;
    }
}

/// <summary>Checks the far end of a connected pipe before any job bytes are sent.</summary>
public interface IPipeServerVerifier
{
    /// <returns>null if the server of <paramref name="pipe"/> may receive the owner's job, otherwise the reason it may not.</returns>
    string? Verify(Stream pipe, string ownerSid, uint sessionId);
}

/// <summary>
/// The real check: asks Windows who serves the pipe (GetNamedPipeServerProcessId), reads that
/// process's token user and session, and applies <see cref="PipeServerPolicy"/>. Windows only.
/// Fails closed: any API failure is a refusal.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PipeServerVerifier : IPipeServerVerifier
{
    private readonly Func<uint, int?> _launchedAgentPid;

    /// <param name="launchedAgentPid">The pid of the agent the launcher started for a session id, or null.</param>
    public PipeServerVerifier(Func<uint, int?> launchedAgentPid) => _launchedAgentPid = launchedAgentPid;

    public string? Verify(Stream pipe, string ownerSid, uint sessionId)
    {
        if (pipe is not NamedPipeClientStream client)
            return "the connection is not a named pipe";

        try
        {
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid))
                return "the pipe server could not be identified";

            string? user = TokenUserOf(pid);
            uint? session = ProcessIdToSessionId(pid, out uint s) ? s : null;
            return PipeServerPolicy.Refusal(
                new PipeServerFacts(pid, _launchedAgentPid(sessionId), user, session), ownerSid, sessionId);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ObjectDisposedException)
        {
            return "the pipe server could not be verified";
        }
    }

    private static string? TokenUserOf(uint pid)
    {
        IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out IntPtr token)) return null;
            try
            {
                GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out int needed);
                if (needed <= 0) return null;
                IntPtr buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (!GetTokenInformation(token, TokenUser, buffer, needed, out _)) return null;
                    // TOKEN_USER starts with a SID_AND_ATTRIBUTES whose first field is the SID pointer.
                    IntPtr sid = Marshal.ReadIntPtr(buffer);
                    return new SecurityIdentifier(sid).Value;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenUser = 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);
}
