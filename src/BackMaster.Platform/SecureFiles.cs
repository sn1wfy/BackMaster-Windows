using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace BackMaster.Platform;

/// <summary>
/// Creates BackMaster's data folders with explicit permissions. %ProgramData% lets
/// standard users create files in subfolders by default, so inheritance is cut and
/// replaced with a fixed list: SYSTEM and Administrators full control, Users read (or
/// nothing, for the private folder holding the phrase verifier).
/// </summary>
public static class SecureFiles
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>
    /// <c>NT SERVICE\TrustedInstaller</c>. A service SID is derived from the service name,
    /// so this value is the same on every Windows 10 and 11 machine and never needs a
    /// name lookup. It owns protected system files; BackMaster borrows it to own its own
    /// install folder.
    /// </summary>
    private static readonly SecurityIdentifier TrustedInstaller =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    public static void EnsureDataDirectories(DataPaths paths)
    {
        Harden(paths.DataDir, usersCanRead: true);
        Harden(paths.PrivateDir, usersCanRead: false);
    }

    public static DirectorySecurity BuildSecurity(bool usersCanRead)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        if (usersCanRead)
            security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, Inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>
    /// A Deny rule that stops members of <c>Users</c> from deleting a folder or anything
    /// inside it. Every interactive account is a member of Users, including students who
    /// are also local administrators, and a Deny ACE overrides the Allow they would get as
    /// administrators, so an ordinary right-click "Delete" is refused. SYSTEM is not a
    /// member of Users, so the service and the MSI uninstaller (run by the Windows
    /// Installer service as LocalSystem) can still remove the files for a real uninstall or
    /// upgrade. This raises the effort needed to delete BackMaster; it cannot stop an
    /// administrator who deliberately takes ownership and rewrites the ACL.
    /// </summary>
    public static FileSystemAccessRule BuildDeleteDenial() => new(
        Users,
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles,
        Inherit, PropagationFlags.None, AccessControlType.Deny);

    /// <summary>
    /// The ACL that locks the install folder the way Windows locks its own system files:
    /// inheritance is cut and replaced with a fixed list. TrustedInstaller and SYSTEM keep
    /// full control; Administrators and Users get only read and execute, so neither delete
    /// nor change-permissions is granted to a signed-in student even when that student is a
    /// local administrator. An explicit Deny on delete reinforces it. The owner is set
    /// separately (see <see cref="LockInstallDirectory"/>), because owning an object always
    /// grants change-permissions and so must be taken away from Administrators too.
    /// </summary>
    public static DirectorySecurity BuildInstallLockSecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(TrustedInstaller, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.ReadAndExecute, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(BuildDeleteDenial());
        return security;
    }

    /// <summary>
    /// Locks the install folder against deletion the way system files are protected: a
    /// fixed ACL where Administrators may only read and run, and the owner is moved off the
    /// Administrators group to TrustedInstaller (or SYSTEM, if setting an arbitrary owner is
    /// refused). Because the owner always keeps change-permissions, moving it away is what
    /// stops a student-administrator from simply re-editing the ACL; the only way back is an
    /// explicit "take ownership", which the self-healing service undoes on its next start.
    /// Needs elevation; SYSTEM (the service) and the MSI uninstaller keep full control, so
    /// uninstall and upgrade still work.
    /// </summary>
    public static void LockInstallDirectory(string directory)
    {
        var dir = new DirectoryInfo(directory);
        if (!dir.Exists) return;

        // The DACL is the protection and only needs change-permissions, which SYSTEM has.
        dir.SetAccessControl(BuildInstallLockSecurity());

        // Moving the owner is the essential second half; setting an owner other than SYSTEM
        // needs SeRestorePrivilege, so fall back to SYSTEM if TrustedInstaller is refused.
        foreach (var owner in new[] { TrustedInstaller, System })
        {
            try
            {
                var ownerOnly = new DirectorySecurity();
                ownerOnly.SetOwner(owner);
                dir.SetAccessControl(ownerOnly);
                return;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
            {
                // Try the next owner; if both fail the DACL above still blocks casual deletion.
            }
        }
    }

    public static void Harden(string directory, bool usersCanRead)
    {
        var dir = new DirectoryInfo(directory);
        if (!dir.Exists) dir.Create();
        var security = BuildSecurity(usersCanRead);
        // Taking ownership away from whoever created the folder needs elevation; the
        // service and the elevated helper have it.
        if (Elevation.IsElevated) security.SetOwner(Administrators);
        dir.SetAccessControl(security);
    }

    /// <summary>
    /// Writes through a temporary file in the same folder and swaps it in, so a crash or
    /// power cut never leaves a half-written policy. The new file inherits the folder's ACL.
    /// </summary>
    public static void WriteAtomic(string path, string content)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }
}
