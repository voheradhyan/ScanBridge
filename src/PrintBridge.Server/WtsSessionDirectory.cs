using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using ScanBridge.Rdp;

namespace PrintBridge.Server;

/// <summary>
/// <see cref="ISessionDirectory"/> over WTS: the remote sessions on this server, each with its
/// user's SID, whether a PC can be on the other end right now, and when the user last did anything.
/// Needs LocalSystem (WTSQueryUserToken). Windows only; not unit-tested. The routing rules over
/// this data are <see cref="JobRouter"/>, which is.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WtsSessionDirectory : ISessionDirectory
{
    private const int WTSSessionInfo = 24;
    private const int LastInputTimeOffset = 192;   // WTSINFOW: after 8 ints, three name fields, then ConnectTime and DisconnectTime
    private const int LogonTimeOffset = 200;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr hServer, uint sessionId, int infoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    public IReadOnlyList<(uint SessionId, SecurityIdentifier User, bool Connected, DateTime LastActivityUtc)> Sessions()
    {
        var result = new List<(uint, SecurityIdentifier, bool, DateTime)>();

        foreach (RdpSession session in RdpSessionInfo.Enumerate())
        {
            // Only remote sessions can have a PC behind them. A disconnected one is still listed
            // (with Connected false) so a reconnecting user's job waits rather than failing.
            if (!session.IsRemote || session.UserName.Length == 0) continue;

            SecurityIdentifier? sid = WtsSessions.SidOf(session.SessionId);
            if (sid is null) continue;

            bool connected = session.State is WtsConnectState.Active or WtsConnectState.Connected;
            result.Add((session.SessionId, sid, connected, LastActivity(session.SessionId)));
        }

        return result;
    }

    private static DateTime LastActivity(uint sessionId)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTSSessionInfo, out IntPtr buffer, out uint size))
            return DateTime.MinValue;

        try
        {
            if (size < LogonTimeOffset + sizeof(long)) return DateTime.MinValue;

            // No input yet reads as zero; the logon time then stands in, so a fresh session still ranks.
            long last = Math.Max(Marshal.ReadInt64(buffer, LastInputTimeOffset), Marshal.ReadInt64(buffer, LogonTimeOffset));
            return last > 0 ? DateTime.FromFileTimeUtc(last) : DateTime.MinValue;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException)
        {
            return DateTime.MinValue;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }
}
