using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace PrintBridge.Server;

/// <summary>
/// The users logged on to this server, with their SIDs, for <see cref="OwnerResolver"/>.
/// Needs LocalSystem (WTSQueryUserToken). Windows only; not unit-tested.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WtsSessions
{
    private const int WTSUserName = 5;
    private const int WTSDomainName = 7;

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public uint SessionId;
        public IntPtr pWinStationName;
        public int State;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(IntPtr hServer, uint reserved, uint version, out IntPtr ppSessionInfo, out uint pCount);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr hServer, uint sessionId, int infoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>Every session that has a user, one entry per session (the same user may appear more than once).</summary>
    public static List<(string User, string Domain, SecurityIdentifier Sid)> LoggedOn()
    {
        var result = new List<(string, string, SecurityIdentifier)>();

        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr list, out uint count))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "WTSEnumerateSessions");

        try
        {
            int stride = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFO>(list + i * stride);

                string user = Query(info.SessionId, WTSUserName);
                if (user.Length == 0) continue; // listening or services session

                SecurityIdentifier? sid = SidOf(info.SessionId);
                if (sid is null) continue;

                result.Add((user, Query(info.SessionId, WTSDomainName), sid));
            }
        }
        finally
        {
            WTSFreeMemory(list);
        }

        return result;
    }

    private static string Query(uint sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out IntPtr buffer, out _)) return "";
        try { return Marshal.PtrToStringUni(buffer) ?? ""; }
        finally { WTSFreeMemory(buffer); }
    }

    internal static SecurityIdentifier? SidOf(uint sessionId)
    {
        if (!WTSQueryUserToken(sessionId, out IntPtr token)) return null;
        try
        {
            // TokenUser of the session's token; WindowsIdentity.User is exactly that.
            using var identity = new WindowsIdentity(token);
            return identity.User;
        }
        finally
        {
            CloseHandle(token);
        }
    }
}
