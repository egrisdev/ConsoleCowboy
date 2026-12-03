using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ConsoleCowboy.Core;

/// <summary>
/// Keeps a data folder chosen with CONSOLECOWBOY_DATA_DIR as private as %APPDATA% is. A folder made elsewhere (directly
/// on C:\, a shared drive) usually lets every user add or change files: someone else could then edit known hosts to
/// trust their own server, or point a connection at it so the saved password goes there.
/// </summary>
[SupportedOSPlatform("windows")]
public static class PrivateFolder
{
    private const FileSystemRights WriteRights =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes |
        FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    /// <summary>
    /// Creates the folder if needed and, if anyone besides this user, SYSTEM and Administrators can change it, limits it
    /// (and what's inside, by inheritance) to those three. Files and folders directly in it that don't follow it (someone
    /// else put them there, or gave them permissions of their own) are made to. Returns true if anything was changed.
    /// </summary>
    /// <exception cref="IOException">The folder can't be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The permissions can't be read or changed.</exception>
    public static bool Secure(string path)
    {
        var dir = Directory.CreateDirectory(path);
        var me = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("No Windows user.");
        bool changed = Limit(dir, me);
        foreach (var entry in dir.EnumerateFileSystemInfos())
            if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) changed |= FollowFolder(entry, me);
        return changed;
    }

    private static bool Limit(DirectoryInfo dir, SecurityIdentifier me)
    {
        var current = dir.GetAccessControl();
        // Before the owner, because full control is what allows taking ownership.
        if (RulesLetOthersWrite(current, me)) dir.SetAccessControl(OnlyFor(me));
        else if (!SomeoneElseOwns(current, me)) return false;
        if (SomeoneElseOwns(current, me)) TakeOwnership(dir, me);
        return true;
    }

    private static DirectorySecurity OnlyFor(SecurityIdentifier me)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[]
                 {
                     me,
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                 })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        return security;
    }

    private static bool FollowFolder(FileSystemInfo entry, SecurityIdentifier me)
    {
        var security = Get(entry);
        bool owned = SomeoneElseOwns(security, me);
        if (!owned && !RulesLetOthersWrite(security, me)) return false;
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
            security.RemoveAccessRuleSpecific(rule);
        Set(entry, security);
        if (owned) TakeOwnership(entry, me);
        return true;
    }

    private static FileSystemSecurity Get(FileSystemInfo entry) =>
        entry is DirectoryInfo dir ? dir.GetAccessControl() : ((FileInfo)entry).GetAccessControl();

    private static void Set(FileSystemInfo entry, FileSystemSecurity security)
    {
        if (entry is DirectoryInfo dir) dir.SetAccessControl((DirectorySecurity)security);
        else ((FileInfo)entry).SetAccessControl((FileSecurity)security);
    }

    private static void TakeOwnership(FileSystemInfo entry, SecurityIdentifier me)
    {
        FileSystemSecurity security = entry is DirectoryInfo ? new DirectorySecurity() : new FileSecurity();
        security.SetOwner(me);
        Set(entry, security);
    }

    /// <summary>
    /// True if a user or group other than <paramref name="me"/>, SYSTEM or Administrators may change the folder or file,
    /// or owns it (an owner may always give themselves more).
    /// </summary>
    public static bool OthersCanWrite(FileSystemSecurity security, SecurityIdentifier me) =>
        RulesLetOthersWrite(security, me) || SomeoneElseOwns(security, me);

    private static bool SomeoneElseOwns(FileSystemSecurity security, SecurityIdentifier me) =>
        security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && !IsTrusted(owner, me);

    private static bool IsTrusted(SecurityIdentifier sid, SecurityIdentifier me) =>
        sid == me || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

    private static bool RulesLetOthersWrite(FileSystemSecurity security, SecurityIdentifier me)
    {
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & WriteRights) == 0) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (!IsTrusted(sid, me) && !sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid)) return true;
        }
        return false;
    }
}
