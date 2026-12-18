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

        LockKey();
        using var key = OpenGuardWritable();
        key.SetValue(ValueName, 1, RegistryValueKind.DWord);
    }


    /// <summary>The DWORD the MSI reads to decide whether a manual uninstall is allowed.</summary>
    public const string UninstallValueName = "AllowUninstall";
    public const string UninstallUntilValueName = "AllowUninstallUntil";

    /// <summary>How long one authorised removal stays open before the service revokes it.</summary>
    public static readonly TimeSpan UninstallWindow = TimeSpan.FromMinutes(15);

    // The window the service itself opened, kept in memory. The registry value is only what
    // the MSI can see; this is the truth. A "1" in the registry without a matching window here
    // was written by someone else (or survived a restart) and is reset at once.
    private readonly object _windowGate = new();
    private DateTimeOffset? _openUntil;

    /// <summary>
    /// Opens a short window during which the MSI will uninstall. Writes it into the SYSTEM-only
    /// Guard key, so only the service (acting on an unlocked request) can set it; a student,
    /// even a local administrator, cannot without first seizing the key. The service closes
    /// it again once the window passes (see <see cref="EnforceUninstallWindow"/>).
    /// </summary>
    public void AllowUninstall(DateTimeOffset nowUtc)
    {
        lock (_windowGate)
        {
            var until = nowUtc + UninstallWindow;
            _openUntil = until;
            if (_file is not null)
            {
                File.WriteAllText(UninstallFile, until.UtcTicks.ToString());
                return;
            }
            using var key = OpenGuardWritable();
            key.SetValue(UninstallValueName, 1, RegistryValueKind.DWord);
            key.SetValue(UninstallUntilValueName, until.UtcTicks, RegistryValueKind.QWord);
        }
    }

    /// <summary>True while a window opened by this service instance is still running.</summary>
    public bool UninstallWindowOpen(DateTimeOffset nowUtc)
    {
        lock (_windowGate) return _openUntil is { } u && nowUtc <= u;
    }

    /// <summary>
    /// Makes the registry agree with the service. Unless this service opened a window that is
    /// still running, the value must exist and be 0: a missing value is recreated (otherwise
    /// "msiexec /x ... BMALLOWUNINSTALL=#1" on the command line could stand in for it), and a
    /// 1 is reset. Call it on start and then every second or so.
    /// </summary>
    public UninstallCheck EnforceUninstallWindow(DateTimeOffset nowUtc)
    {
        lock (_windowGate)
        {
            if (_openUntil is { } until && nowUtc <= until) return UninstallCheck.Open;
            bool hadWindow = _openUntil is not null;
            _openUntil = null;

            int? value = ReadUninstallValue(out bool unreadable);
            if (value == 0 && !unreadable) return UninstallCheck.Closed;

            WriteClosed();
            if (unreadable) return UninstallCheck.Forged;
            if (value is null) return _file is null ? UninstallCheck.Recreated : UninstallCheck.Closed;
            return hadWindow ? UninstallCheck.Expired : UninstallCheck.Forged;
        }
    }

    /// <summary>
    /// Puts the Guard key's permissions back: owned by SYSTEM, SYSTEM full control,
    /// Administrators read only. Unlike <see cref="Set"/> it records nothing, so it can run
    /// before any phrase exists. If an administrator took ownership and removed SYSTEM's
    /// access, the service takes ownership back first (SYSTEM holds that privilege).
    /// </summary>
    public void LockKey()
    {
        if (_file is not null) return;
        Registry.LocalMachine.CreateSubKey(KeyPath, writable: true).Dispose();
        LockOpenKey();
    }

    private string UninstallFile => _file + ".uninstall";

    /// <summary>The raw DWORD (null when missing). Unreadable counts as tampering.</summary>
    private int? ReadUninstallValue(out bool unreadable)
    {
        unreadable = false;
        try
        {
            if (_file is not null) return File.Exists(UninstallFile) ? 1 : 0;
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
            return key?.GetValue(UninstallValueName) switch
            {
                null => null,
                int v => v,
                _ => -1, // the wrong type: someone wrote it by hand
            };
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException or IOException)
        {
            unreadable = true;
            return null;
        }
    }

    private void WriteClosed()
    {
        if (_file is not null)
        {
            try { File.Delete(UninstallFile); } catch (IOException) { }
            return;
        }
        try
        {
            using var key = OpenGuardWritable();
            key.SetValue(UninstallValueName, 0, RegistryValueKind.DWord);
            key.DeleteValue(UninstallUntilValueName, throwOnMissingValue: false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException or IOException)
        {
            // The key's permissions were changed: take it back, then try once more.
            LockKey();
            using var key = OpenGuardWritable();
            key.SetValue(UninstallValueName, 0, RegistryValueKind.DWord);
            key.DeleteValue(UninstallUntilValueName, throwOnMissingValue: false);
        }
    }

    private static RegistryKey OpenGuardWritable()
    {
        Registry.LocalMachine.CreateSubKey(KeyPath, writable: true).Dispose();
        return Registry.LocalMachine.OpenSubKey(KeyPath, writable: true)
            ?? throw new IOException($@"HKLM\{KeyPath} could not be opened.");
    }

    /// <summary>Owner first (so a seized key is reclaimed), then the fixed permission list.</summary>
    private static void LockOpenKey()
    {
        TakeOwnershipPrivilege.TryEnable();
        try
        {
            using var ownerKey = Registry.LocalMachine.OpenSubKey(KeyPath, RegistryKeyPermissionCheck.Default, RegistryRights.TakeOwnership);
            if (ownerKey is not null)
            {
                var owner = new RegistrySecurity();
                owner.SetOwner(System);
                ownerKey.SetAccessControl(owner);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException or InvalidOperationException)
        {
            // Not reclaimable this way; the DACL step below still works while SYSTEM has access.
        }

        using var key = Registry.LocalMachine.OpenSubKey(KeyPath, RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadKey | RegistryRights.SetValue | RegistryRights.ChangePermissions | RegistryRights.TakeOwnership)
            ?? throw new IOException($@"HKLM\{KeyPath} could not be opened.");
        var security = new RegistrySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new RegistryAccessRule(System, RegistryRights.FullControl, InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new RegistryAccessRule(Administrators, RegistryRights.ReadKey, InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        key.SetAccessControl(security);

        // The owner can always rewrite the permissions, so it must not stay Administrators.
        var ownerOnly = new RegistrySecurity();
        ownerOnly.SetOwner(System);
        key.SetAccessControl(ownerOnly);
    }

    /// <summary>
    /// SYSTEM holds SeTakeOwnershipPrivilege but it starts disabled; enabling it lets the
    /// service reclaim a key whose owner and permissions an administrator changed.
    /// </summary>
    private static class TakeOwnershipPrivilege
    {
        private const int SeTakeOwnership = 9;

        [System.Runtime.InteropServices.DllImport("ntdll.dll")]
        private static extern int RtlAdjustPrivilege(int privilege, bool enable, bool currentThread, out bool wasEnabled);

        public static void TryEnable()
        {
            try { RtlAdjustPrivilege(SeTakeOwnership, true, false, out _); }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }
}

/// <summary>What <see cref="PhraseMarker.EnforceUninstallWindow"/> found.</summary>
public enum UninstallCheck
{
    /// <summary>No window, and the registry already said so.</summary>
    Closed,
    /// <summary>A window this service opened is still running.</summary>
    Open,
    /// <summary>The window's 15 minutes passed; it was closed.</summary>
    Expired,
    /// <summary>The value was missing (first start, or deleted) and was written as 0.</summary>
    Recreated,
    /// <summary>A 1, a wrong type or locked-out permissions the service did not cause: reset.</summary>
    Forged,
}
