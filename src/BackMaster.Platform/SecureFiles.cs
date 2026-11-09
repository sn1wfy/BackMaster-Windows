using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace BackMaster.Platform;

/// <summary>
/// Creates BackMaster's data folders with explicit permissions. %ProgramData% lets
/// standard users create files in subfolders by default, so inheritance is cut and
/// replaced with a fixed list. Only SYSTEM (the service) may change anything: on classroom
/// PCs the students are local administrators, so Administrators get read access only, and
/// nothing at all in the private folder that holds the phrase verifier. Settings change
/// solely through the service, which checks the phrase first.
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

    /// <summary>
    /// The data folder's ACL: SYSTEM full control; Administrators and Users read only, and
    /// a Deny on delete for Users. The private folder (<paramref name="usersCanRead"/> false)
    /// gets SYSTEM alone, so even an administrator cannot read, replace or delete the verifier
    /// without first taking ownership.
    /// </summary>
    public static DirectorySecurity BuildSecurity(bool usersCanRead)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        if (usersCanRead)
        {
            security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.ReadAndExecute, Inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, Inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(BuildDeleteDenial());
        }
        return security;
    }

    /// <summary>True when this process runs as LocalSystem, i.e. as the installed service.</summary>
    public static bool RunningAsSystem
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.IsSystem;
        }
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

        // Files keep the owner the installer gave them (Administrators), and an owner can
        // always grant itself delete. Hand every file and subfolder to SYSTEM and drop any
        // explicit entries, so they carry only the folder's inherited lock.
        ResetChildren(dir, recurse: true);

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
        // The owner can always rewrite the ACL, so it must be SYSTEM, not Administrators.
        // Only the service runs as SYSTEM; an elevated administrator cannot assign SYSTEM
        // as owner without extra privileges, and falls back to Administrators.
        if (RunningAsSystem) security.SetOwner(System);
        else if (Elevation.IsElevated) security.SetOwner(Administrators);
        dir.SetAccessControl(security);
        if (RunningAsSystem) ResetChildren(dir, recurse: false);
    }

    /// <summary>
    /// Makes SYSTEM the owner of everything under <paramref name="dir"/> and removes any
    /// explicit permission entries, so each item carries only what it inherits from its
    /// folder. Subfolders with their own protected ACL (the private folder) are left alone.
    /// Runs as SYSTEM only; elsewhere it does nothing.
    /// </summary>
    public static void ResetChildren(DirectoryInfo dir, bool recurse)
    {
        if (!RunningAsSystem) return;
        foreach (var file in dir.EnumerateFiles())
            ResetToInherited(file);
        if (!recurse) return;
        foreach (var sub in dir.EnumerateDirectories())
        {
            if (sub.GetAccessControl().AreAccessRulesProtected) continue;
            ResetToInherited(sub);
            ResetChildren(sub, recurse: true);
        }
    }

    private static void ResetToInherited(FileSystemInfo item)
    {
        try
        {
            switch (item)
            {
                case FileInfo file:
                {
                    var s = file.GetAccessControl();
                    StripToInherited(s);
                    file.SetAccessControl(s);
                    break;
                }
                case DirectoryInfo d:
                {
                    var s = d.GetAccessControl();
                    StripToInherited(s);
                    d.SetAccessControl(s);
                    break;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
        {
            // An item in use or vanished; the next service start tries again.
        }
    }

    private static void StripToInherited(FileSystemSecurity security)
    {
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
            security.PurgeAccessRules(rule.IdentityReference);
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        security.SetOwner(System);
    }

    /// <summary>
    /// Writes through a temporary file in the same folder and swaps it in, so a crash or
    /// power cut never leaves a half-written policy. The new file inherits the folder's ACL;
    /// when the service writes it, SYSTEM also becomes its owner (a file created by SYSTEM
    /// is otherwise owned by Administrators, who could then grant themselves write access).
    /// </summary>
    public static void WriteAtomic(string path, string content)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
        if (RunningAsSystem) ResetToInherited(new FileInfo(path));
    }
}
