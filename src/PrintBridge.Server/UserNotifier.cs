using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>Tells the person who printed that their job did not make it (review finding I2).</summary>
public interface IUserNotifier
{
    /// <summary>Shows a message in <paramref name="sessionId"/>. Must not block waiting for the user to dismiss it.</summary>
    void Notify(uint sessionId, string title, string message);
}

/// <summary>What a failed-job message says. Pure, so the wording is unit-tested.</summary>
public static class FailureNotice
{
    public const string Title = "PrintBridge";
    private const int MaxNameLength = 80;

    public static string Message(string documentName, string reason)
    {
        string name = string.IsNullOrWhiteSpace(documentName) ? "your document" : $"\"{Shorten(documentName.Trim())}\"";
        return $"PrintBridge could not print {name}.{Environment.NewLine}{Environment.NewLine}{reason}";
    }

    private static string Shorten(string name) =>
        name.Length <= MaxNameLength ? name : name[..(MaxNameLength - 1)] + "…";
}

/// <summary>
/// <see cref="IUserNotifier"/> over WTSSendMessage from the service (LocalSystem). With the Local
/// Port route the spooler retires a job once the port has its bytes, so the spooler's own status
/// text is rarely seen; this message is how the person on the server learns the job failed.
/// bWait is false: the call returns at once and the box stays until dismissed or the timeout. Windows
/// only; not unit-tested.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WtsUserNotifier : IUserNotifier
{
    private const uint MB_OK = 0x0;
    private const uint MB_ICONWARNING = 0x30;
    private const uint TimeoutSeconds = 60;

    public void Notify(uint sessionId, string title, string message)
    {
        try
        {
            if (!WTSSendMessageW(IntPtr.Zero, sessionId,
                    title, (uint)(title.Length * 2), message, (uint)(message.Length * 2),
                    MB_OK | MB_ICONWARNING, TimeoutSeconds, out _, bWait: false))
            {
                PrintLog.Logger.Warning("Could not notify session {Session} (error {Error})",
                    sessionId, Marshal.GetLastWin32Error());
            }
        }
        catch (Exception ex)
        {
            PrintLog.Logger.Warning(ex, "Could not notify session {Session}", sessionId);
        }
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSSendMessageW(
        IntPtr hServer, uint sessionId,
        string pTitle, uint titleLength, string pMessage, uint messageLength,
        uint style, uint timeout, out uint pResponse,
        [MarshalAs(UnmanagedType.Bool)] bool bWait);
}
