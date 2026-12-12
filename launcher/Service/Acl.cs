using System.Security.AccessControl;
using System.Security.Principal;

namespace FreeLLMAPI.Service;

/// <summary>
/// Explicit access entries through the Windows ACL API rather than icacls: a SID needs no
/// name lookup, so the service account's entries can be set before the service exists and
/// removed after it is gone. Reparse points are never followed: these folders are writable
/// by the user, and the elevated setup must not be steered into granting access elsewhere.
/// </summary>
internal static class Acl
{
    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    /// <summary>An entry its contents inherit. Skipped when already there: every change
    /// re-propagates through the whole folder, which for a checkout with node_modules is slow.</summary>
    public static void GrantFolder(string dir, SecurityIdentifier sid, FileSystemRights rights)
    {
        var info = RealDirectory(dir);
        var security = info.GetAccessControl(AccessControlSections.Access);
        if (Covers(security, sid, rights, Inherit)) return;
        security.SetAccessRule(new FileSystemAccessRule(sid, rights, Inherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    public static void GrantFile(string file, SecurityIdentifier sid, FileSystemRights rights)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        var security = info.GetAccessControl(AccessControlSections.Access);
        if (Covers(security, sid, rights, InheritanceFlags.None)) return;
        security.SetAccessRule(new FileSystemAccessRule(sid, rights, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    /// <summary>
    /// The folder and every entry in it, each explicitly: FreeLLMAPI blocks inheritance on its
    /// database files and backup folder, so an entry on the folder alone would not reach them.
    /// </summary>
    public static void GrantTree(string dir, SecurityIdentifier sid, FileSystemRights rights)
    {
        GrantFolder(dir, sid, rights);
        foreach (var entry in Contents(dir))
        {
            if (entry is DirectoryInfo sub) GrantFolder(sub.FullName, sid, rights);
            else GrantFile(entry.FullName, sid, rights);
        }
    }

    public static bool CoversFolder(string dir, SecurityIdentifier sid, FileSystemRights rights) =>
        Covers(RealDirectory(dir).GetAccessControl(AccessControlSections.Access), sid, rights, Inherit);

    /// <summary>Removes the SID's explicit entries; nothing happens to a folder that has none.</summary>
    public static void RevokeFolder(string dir, SecurityIdentifier sid)
    {
        var info = new DirectoryInfo(dir);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        var security = info.GetAccessControl(AccessControlSections.Access);
        if (!Explicit(security).Any(rule => rule.IdentityReference.Equals(sid))) return;
        security.PurgeAccessRules(sid);
        info.SetAccessControl(security);
    }

    public static void RevokeFile(string file, SecurityIdentifier sid)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        var security = info.GetAccessControl(AccessControlSections.Access);
        if (!Explicit(security).Any(rule => rule.IdentityReference.Equals(sid))) return;
        security.PurgeAccessRules(sid);
        info.SetAccessControl(security);
    }

    public static void RevokeTree(string dir, SecurityIdentifier sid)
    {
        if (!Directory.Exists(dir)) return;
        RevokeFolder(dir, sid);
        foreach (var entry in Contents(dir))
        {
            if (entry is DirectoryInfo sub) RevokeFolder(sub.FullName, sid);
            else RevokeFile(entry.FullName, sid);
        }
    }

    public static DirectoryInfo RealDirectory(string dir)
    {
        var info = new DirectoryInfo(dir);
        if (!info.Exists) throw new DirectoryNotFoundException("Folder tidak ada: " + dir);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Folder ini symlink/junction, jadi permission tidak diubah: " + dir);
        return info;
    }

    private static bool Covers(FileSystemSecurity security, SecurityIdentifier sid, FileSystemRights rights, InheritanceFlags inheritance) =>
        Explicit(security).Any(rule =>
            rule.AccessControlType == AccessControlType.Allow
            && rule.IdentityReference.Equals(sid)
            && (rule.FileSystemRights & rights) == rights
            && rule.InheritanceFlags == inheritance
            && rule.PropagationFlags == PropagationFlags.None);

    private static IEnumerable<FileSystemAccessRule> Explicit(FileSystemSecurity security) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();

    private static IEnumerable<FileSystemInfo> Contents(string dir) =>
        new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint, // Neither listed nor entered.
        });
}
