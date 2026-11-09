using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace BackMaster.Platform;

/// <summary>
/// Remembers that an unlock phrase has been set on this PC, in a different place from the
/// phrase verifier itself. Without it, deleting the verifier would look exactly like a fresh
/// install and reopen first-time setup without the phrase. With it, a missing verifier is
/// reported as tampering and nothing unlocks until the phrase is reset deliberately.
/// The installed service keeps it in <c>HKLM\SOFTWARE\BackMaster\Guard</c>, writable only by
/// SYSTEM; the MSI removes that key on uninstall. Test runs keep it in a file instead.
/// </summary>
public sealed class PhraseMarker
{
    public const string KeyPath = @"SOFTWARE\BackMaster\Guard";
    public const string ValueName = "PhraseSet";

    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private readonly string? _file;

    private PhraseMarker(string? file) => _file = file;

    /// <summary>The real marker, in the SYSTEM-only registry key. Setting it needs SYSTEM.</summary>
    public static PhraseMarker InRegistry() => new(null);

    /// <summary>A plain file, for test runs that must not touch the registry.</summary>
    public static PhraseMarker InFile(string path) => new(path);

    public bool IsSet
    {
        get
        {
            if (_file is not null) return File.Exists(_file);
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
                return key?.GetValue(ValueName) is int v && v == 1;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or SecurityException or IOException)
            {
                // Unreadable means someone changed its permissions; treat that as "set" so
                // it can never be used to reopen first-time setup.
                return true;
            }
        }
    }

    /// <summary>
    /// Records that a phrase exists and (re)locks the key: SYSTEM full control and owner,
    /// Administrators read only. Called whenever a phrase is saved and at every service
    /// start while a valid verifier exists, so an edited key does not stay edited.
    /// </summary>
    public void Set()
    {
        if (_file is not null)
        {
            File.WriteAllText(_file, "1");
            return;
        }

        Registry.LocalMachine.CreateSubKey(KeyPath, writable: true).Dispose();
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadKey | RegistryRights.SetValue | RegistryRights.ChangePermissions | RegistryRights.TakeOwnership)
            ?? throw new IOException($@"HKLM\{KeyPath} could not be opened.");
        key.SetValue(ValueName, 1, RegistryValueKind.DWord);

        var security = new RegistrySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new RegistryAccessRule(System, RegistryRights.FullControl, InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new RegistryAccessRule(Administrators, RegistryRights.ReadKey, InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        key.SetAccessControl(security);

        // The owner can always rewrite the permissions, so it must not stay Administrators.
        var owner = new RegistrySecurity();
        owner.SetOwner(System);
        key.SetAccessControl(owner);
    }
}
