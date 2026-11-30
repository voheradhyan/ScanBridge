using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using ScanBridge.Common;

namespace PrintBridge.Server;

/// <summary>How much a folder under %ProgramData%\PrintBridge can be trusted.</summary>
public enum FolderVerdict
{
    /// <summary>Does not exist; safe to create.</summary>
    Missing,

    /// <summary>A real folder owned by Administrators or SYSTEM.</summary>
    Trusted,

    /// <summary>A junction or other reparse point: the real target is somewhere else.</summary>
    Redirected,

    /// <summary>A real folder owned by someone else (a standard user pre-created it).</summary>
    WrongOwner,
}

/// <summary>
/// Guards the service's data folder (job buffer and logs), review finding C2.
///
/// %ProgramData% lets every user create folders in it. A standard user could therefore create
/// %ProgramData%\PrintBridge first, own it, and make <c>spool</c> a junction to a folder they can
/// read: the SYSTEM service would then write every user's documents there, re-ACL the target and
/// sweep it. So the elevated installer creates the folders itself, with a protected
/// SYSTEM + Administrators DACL owned by Administrators, and replaces anything it finds that is a
/// reparse point or not owned by Administrators/SYSTEM. The service never adopts such a folder: it
/// refuses to start, and says why in the event log.
/// </summary>
public static class ProtectedFolder
{
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string SystemSid = "S-1-5-18";

    /// <summary>The decision, separated from the file system so it is testable on any OS. A reparse point is never trusted, whoever owns it.</summary>
    public static FolderVerdict Judge(bool exists, bool isReparsePoint, string? ownerSid)
    {
        if (!exists) return FolderVerdict.Missing;
        if (isReparsePoint) return FolderVerdict.Redirected;
        return IsTrustedOwner(ownerSid) ? FolderVerdict.Trusted : FolderVerdict.WrongOwner;
    }

    public static bool IsTrustedOwner(string? sid) =>
        string.Equals(sid, AdministratorsSid, StringComparison.OrdinalIgnoreCase)
        || string.Equals(sid, SystemSid, StringComparison.OrdinalIgnoreCase);

    public static string Describe(FolderVerdict verdict, string path) => verdict switch
    {
        FolderVerdict.Redirected => $"{path} is a junction or symbolic link, not a real folder",
        FolderVerdict.WrongOwner => $"{path} is not owned by Administrators or SYSTEM",
        _ => $"{path} is fine",
    };

    [SupportedOSPlatform("windows")]
    public static FolderVerdict Inspect(string path)
    {
        var info = new DirectoryInfo(path);
        bool exists = info.Exists;
        if (!exists) return Judge(false, false, null);

        bool reparse = info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null;
        // Owner is only read once it is known not to be a link: GetAccessControl follows the link.
        string? owner = reparse
            ? null
            : (info.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value;
        return Judge(true, reparse, owner);
    }

    /// <summary>
    /// For the elevated installer: leaves <paramref name="path"/> a real, protected folder owned by
    /// Administrators, replacing a redirected or foreign one. Returns true if something was replaced.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool EnsureForInstall(string path)
    {
        bool replaced = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            FolderVerdict verdict = Inspect(path);
            switch (verdict)
            {
                case FolderVerdict.Trusted:
                    SecureDirectory.HardenForSystemOnly(path);
                    return replaced;

                case FolderVerdict.Missing:
                    // Created with the protected DACL in one step: there is no window where it is open.
                    new DirectoryInfo(path).Create(SecureDirectory.SystemOnlyPolicy());
                    break; // re-inspect: someone may have won the race to create it

                default:
                    // A link is removed as a link (its target is untouched); a foreign real folder is removed with its contents.
                    Directory.Delete(path, recursive: verdict == FolderVerdict.WrongOwner);
                    replaced = true;
                    break;
            }
        }

        throw new InvalidOperationException(
            $"Could not create {path} as a protected folder; another process keeps replacing it.");
    }

    /// <summary>
    /// For the service: creates the folder securely if it is missing, hardens it if trusted, and
    /// returns why it refuses to use it otherwise (null when fine).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string? RefusalForService(string path)
    {
        FolderVerdict verdict = Inspect(path);
        if (verdict == FolderVerdict.Missing)
        {
            try { new DirectoryInfo(path).Create(SecureDirectory.SystemOnlyPolicy()); }
            catch (IOException) { /* lost a race: judged again below */ }
            verdict = Inspect(path);
        }

        if (verdict != FolderVerdict.Trusted) return Describe(verdict, path);

        SecureDirectory.HardenForSystemOnly(path);
        return null;
    }
}
