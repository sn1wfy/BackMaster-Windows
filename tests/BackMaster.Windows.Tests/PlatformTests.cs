using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using BackMaster.Core.Filtering;
using BackMaster.Core.Ipc;
using BackMaster.Core.Policy;
using BackMaster.Core.Scheduling;
using BackMaster.Core.Security;
using BackMaster.Platform;

namespace BackMaster.Windows.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("BackMasterTests-").FullName;
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

public class HostsFileWriterTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Blocks_and_unblocks_while_preserving_non_ascii_bytes()
    {
        string hosts = Path.Combine(_dir.Path, "hosts");
        // 0xE8 is "и" in Windows-1251; the writer must not re-encode it.
        byte[] original = Encoding.ASCII.GetBytes("# comment ").Concat(new byte[] { 0xE8 }).Concat(Encoding.ASCII.GetBytes("\r\n127.0.0.1 a.local\r\n")).ToArray();
        File.WriteAllBytes(hosts, original);
        var writer = new HostsFileWriter(hosts);

        Assert.True(writer.Apply(new[] { "chatgpt.com" }));
        Assert.True(writer.IsBlocking());
        Assert.Contains("0.0.0.0 www.chatgpt.com", File.ReadAllText(hosts));
        Assert.False(writer.Apply(new[] { "chatgpt.com" })); // already correct: no write

        Assert.True(writer.Apply(Array.Empty<string>()));
        Assert.Equal(original, File.ReadAllBytes(hosts));
        Assert.False(writer.IsBlocking());
    }

    [Fact]
    public void A_read_only_hosts_file_is_still_updated()
    {
        string hosts = Path.Combine(_dir.Path, "hosts");
        File.WriteAllText(hosts, "127.0.0.1 a.local\r\n");
        File.SetAttributes(hosts, FileAttributes.ReadOnly);
        Assert.True(new HostsFileWriter(hosts).Apply(new[] { "poki.com" }));
        Assert.Contains(HostsSection.BeginMarker, File.ReadAllText(hosts));
    }
}

public class PolicyStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private DataPaths Paths => new(_dir.Path, Path.Combine(_dir.Path, "hosts"));

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_change_writes_the_policy_and_only_a_hash_of_the_phrase()
    {
        var change = new PolicyChange(ClassroomPolicy.Default with { Access = new AccessSection("Ctrl+Alt+F8") },
            PhraseVerifier.Create("учителска фраза", 100_000));
        PolicyStore.Apply(Paths, change, harden: false);

        Assert.Equal("Ctrl+Alt+F8", PolicyStore.LoadOrDefault(Paths).Access.Hotkey);
        Assert.True(PhraseVerifier.Verify("учителска фраза", PolicyStore.ReadVerifier(Paths)));
        Assert.DoesNotContain("учителска", File.ReadAllText(Paths.VerifierFile));
        Assert.DoesNotContain("pbkdf2", File.ReadAllText(Paths.PolicyFile));
    }

    [Fact]
    public void An_invalid_policy_is_not_written()
    {
        var bad = ClassroomPolicy.Default with { Access = new AccessSection("B") };
        Assert.Throws<InvalidDataException>(() => PolicyStore.Apply(Paths, new PolicyChange(bad, null), harden: false));
        Assert.False(File.Exists(Paths.PolicyFile));
    }

    [Fact]
    public void Keeping_the_phrase_leaves_the_verifier_alone()
    {
        string verifier = PhraseVerifier.Create("първа фраза!", 100_000);
        PolicyStore.Apply(Paths, new PolicyChange(ClassroomPolicy.Default, verifier), harden: false);
        PolicyStore.Apply(Paths, new PolicyChange(ClassroomPolicy.Default, null), harden: false);
        Assert.Equal(verifier, PolicyStore.ReadVerifier(Paths));
    }

    [Fact]
    public void Without_files_the_shipped_default_is_used()
    {
        var p = PolicyStore.LoadOrDefault(Paths);
        Assert.Equal(EnforcementMode.Scheduled, p.Schedule.Mode);
        Assert.Equal(2, p.Schedule.Periods.Count);
        Assert.Null(PolicyStore.ReadVerifier(Paths));
    }
}

public class PolicyGuardTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly PolicyGuard _guard;
    private DataPaths Paths => new(_dir.Path, Path.Combine(_dir.Path, "hosts"));

    public PolicyGuardTests() => _guard = new PolicyGuard(Paths, harden: false);

    public void Dispose()
    {
        _guard.Dispose();
        _dir.Dispose();
    }

    private static ClassroomPolicy Custom => ClassroomPolicy.Default with { Access = new AccessSection("Ctrl+Alt+F8") };

    [Fact]
    public void First_start_creates_the_policy_and_the_saved_copy()
    {
        var repair = _guard.Repair();
        Assert.NotNull(repair);
        Assert.False(repair!.Tampering);
        Assert.True(File.Exists(Paths.PolicyFile));
        Assert.Equal(File.ReadAllText(Paths.PolicyFile), File.ReadAllText(Paths.PolicyBackupFile));
        Assert.Null(_guard.Repair());
    }

    [Fact]
    public void A_guarded_policy_cannot_be_deleted_overwritten_or_renamed()
    {
        _guard.Save(new PolicyChange(Custom, null));
        Assert.Throws<IOException>(() => File.Delete(Paths.PolicyFile));
        Assert.Throws<IOException>(() => File.WriteAllText(Paths.PolicyFile, "{}"));
        Assert.Throws<IOException>(() => File.Move(Paths.PolicyFile, Paths.PolicyFile + ".old"));
        // Reading is still allowed, so the tray can show the settings.
        Assert.Equal("Ctrl+Alt+F8", PolicyStore.LoadOrDefault(Paths).Access.Hotkey);
    }

    [Fact]
    public void A_deleted_policy_is_restored_from_the_saved_copy()
    {
        _guard.Save(new PolicyChange(Custom, null));
        _guard.Dispose(); // as if the service had been killed
        File.Delete(Paths.PolicyFile);

        var repair = _guard.Repair();
        Assert.True(repair?.Tampering);
        Assert.Equal("Ctrl+Alt+F8", PolicyStore.LoadOrDefault(Paths).Access.Hotkey);
    }

    [Fact]
    public void A_planted_policy_is_replaced_by_the_saved_copy()
    {
        _guard.Save(new PolicyChange(Custom, null));
        _guard.Dispose();
        var planted = ClassroomPolicy.Default with { Schedule = ClassroomPolicy.Default.Schedule with { Mode = EnforcementMode.AlwaysOff } };
        File.WriteAllText(Paths.PolicyFile, PolicyLoader.Serialize(planted));

        Assert.True(_guard.Repair()?.Tampering);
        var restored = PolicyStore.LoadOrDefault(Paths);
        Assert.Equal(EnforcementMode.Scheduled, restored.Schedule.Mode);
        Assert.Equal("Ctrl+Alt+F8", restored.Access.Hotkey);
    }

    [Fact]
    public void An_existing_policy_is_adopted_on_upgrade()
    {
        Directory.CreateDirectory(Paths.DataDir);
        File.WriteAllText(Paths.PolicyFile, PolicyLoader.Serialize(Custom));

        Assert.Null(_guard.Repair());
        Assert.Equal(File.ReadAllText(Paths.PolicyFile), File.ReadAllText(Paths.PolicyBackupFile));
    }
}

public class UninstallWindowTests : IDisposable
{
    private readonly TempDir _dir = new();
    private PhraseMarker Marker() => PhraseMarker.InFile(Path.Combine(_dir.Path, "phrase-was-set"));
    private string Flag => Path.Combine(_dir.Path, "phrase-was-set.uninstall");
    private static readonly DateTimeOffset T0 = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Nothing_open_means_closed()
    {
        Assert.Equal(UninstallCheck.Closed, Marker().EnforceUninstallWindow(T0));
        Assert.False(File.Exists(Flag));
    }

    [Fact]
    public void An_authorised_window_stays_open_for_fifteen_minutes_then_closes()
    {
        var marker = Marker();
        marker.AllowUninstall(T0);
        Assert.True(File.Exists(Flag));
        Assert.Equal(UninstallCheck.Open, marker.EnforceUninstallWindow(T0 + TimeSpan.FromMinutes(14)));
        Assert.True(marker.UninstallWindowOpen(T0 + TimeSpan.FromMinutes(14)));

        Assert.Equal(UninstallCheck.Expired, marker.EnforceUninstallWindow(T0 + TimeSpan.FromMinutes(16)));
        Assert.False(File.Exists(Flag));
        Assert.Equal(UninstallCheck.Closed, marker.EnforceUninstallWindow(T0 + TimeSpan.FromMinutes(17)));
    }

    [Fact]
    public void A_flag_the_service_did_not_open_is_reset_as_forged()
    {
        File.WriteAllText(Flag, (T0 + TimeSpan.FromHours(1)).UtcTicks.ToString());
        Assert.Equal(UninstallCheck.Forged, Marker().EnforceUninstallWindow(T0));
        Assert.False(File.Exists(Flag));
    }

    [Fact]
    public void A_restart_closes_a_window_opened_before_it()
    {
        Marker().AllowUninstall(T0);
        var afterRestart = Marker(); // a new service instance has no window in memory
        Assert.NotEqual(UninstallCheck.Open, afterRestart.EnforceUninstallWindow(T0 + TimeSpan.FromMinutes(1)));
        Assert.False(File.Exists(Flag));
    }
}

public class SecureFilesTests
{
    [Fact]
    public void Data_folder_acl_is_protected_and_only_system_can_write()
    {
        var acl = SecureFiles.BuildSecurity(usersCanRead: true);
        Assert.True(acl.AreAccessRulesProtected);
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        var users = Assert.Single(rules, r => r.IdentityReference.Equals(usersSid) && r.AccessControlType == AccessControlType.Allow);
        Assert.Equal(FileSystemRights.ReadAndExecute, users.FileSystemRights & ~FileSystemRights.Synchronize);
        Assert.Contains(rules, r => r.IdentityReference.Equals(usersSid) && r.AccessControlType == AccessControlType.Deny);

        // Students are local administrators, so Administrators must not be able to write,
        // delete or re-permission policy.json themselves.
        var admins = Assert.Single(rules, r => r.IdentityReference.Equals(adminsSid));
        Assert.Equal(AccessControlType.Allow, admins.AccessControlType);
        Assert.Equal(FileSystemRights.ReadAndExecute, admins.FileSystemRights & ~FileSystemRights.Synchronize);

        Assert.Contains(rules, r => r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)) && r.FileSystemRights == FileSystemRights.FullControl);
    }

    [Fact]
    public void Private_folder_acl_is_system_only()
    {
        var rules = SecureFiles.BuildSecurity(usersCanRead: false).GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        var rule = Assert.Single(rules);
        Assert.Equal(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), rule.IdentityReference);
        Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
    }

    [Fact]
    public void Delete_denial_denies_only_delete_and_only_to_users()
    {
        var rule = SecureFiles.BuildDeleteDenial();
        Assert.Equal(AccessControlType.Deny, rule.AccessControlType);
        Assert.Equal(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), rule.IdentityReference);
        // Delete + delete-child are denied, and nothing that would stop the program running.
        Assert.Equal(FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles, rule.FileSystemRights);
        Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rule.InheritanceFlags);
    }

    [Fact]
    public void Install_lock_lets_administrators_read_but_not_delete()
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var trustedInstaller = new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

        var acl = SecureFiles.BuildInstallLockSecurity();
        Assert.True(acl.AreAccessRulesProtected);
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();

        // Administrators may read and run, but hold no Delete or Change-Permissions right.
        var admin = Assert.Single(rules, r => r.IdentityReference.Equals(administrators) && r.AccessControlType == AccessControlType.Allow);
        Assert.Equal(FileSystemRights.ReadAndExecute, admin.FileSystemRights & ~FileSystemRights.Synchronize);
        Assert.Equal((FileSystemRights)0, admin.FileSystemRights & (FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions));

        // SYSTEM and TrustedInstaller keep full control, so the service and the uninstaller still work.
        Assert.Contains(rules, r => r.IdentityReference.Equals(system) && r.FileSystemRights == FileSystemRights.FullControl);
        Assert.Contains(rules, r => r.IdentityReference.Equals(trustedInstaller) && r.FileSystemRights == FileSystemRights.FullControl);

        // And an explicit Deny on delete for Users reinforces it.
        Assert.Contains(rules, r => r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)) && r.AccessControlType == AccessControlType.Deny);
    }
}

public class ServiceLockTests
{
    // Service access rights (winsvc.h) and standard rights.
    private const int ChangeConfig = 0x0002, Start = 0x0010, Stop = 0x0020, PauseContinue = 0x0040;
    private const int Delete = 0x10000, WriteDac = 0x40000, WriteOwner = 0x80000;

    private static int MaskFor(WellKnownSidType who)
    {
        var sid = new SecurityIdentifier(who, null);
        var sd = new RawSecurityDescriptor(ServiceLock.Sddl);
        return sd.DiscretionaryAcl!.Cast<CommonAce>()
            .Where(a => a.AceQualifier == AceQualifier.AccessAllowed && a.SecurityIdentifier.Equals(sid))
            .Aggregate(0, (mask, a) => mask | a.AccessMask);
    }

    [Fact]
    public void Administrators_can_start_but_not_stop_reconfigure_or_delete_the_service()
    {
        int admins = MaskFor(WellKnownSidType.BuiltinAdministratorsSid);
        Assert.NotEqual(0, admins & Start);
        foreach (int right in new[] { Stop, PauseContinue, ChangeConfig, Delete, WriteDac, WriteOwner })
            Assert.Equal(0, admins & right);
    }

    [Fact]
    public void System_keeps_full_control_so_uninstall_and_upgrade_still_work()
    {
        int system = MaskFor(WellKnownSidType.LocalSystemSid);
        foreach (int right in new[] { Start, Stop, PauseContinue, ChangeConfig, Delete, WriteDac, WriteOwner })
            Assert.NotEqual(0, system & right);
    }

    [Fact]
    public void The_list_has_no_deny_entries_and_nothing_for_everyone()
    {
        var sd = new RawSecurityDescriptor(ServiceLock.Sddl);
        var aces = sd.DiscretionaryAcl!.Cast<CommonAce>().ToList();
        Assert.All(aces, a => Assert.Equal(AceQualifier.AccessAllowed, a.AceQualifier));
        Assert.DoesNotContain(aces, a => a.SecurityIdentifier.Equals(new SecurityIdentifier(WellKnownSidType.WorldSid, null)));
    }
}

public class PipeTests
{
    [Fact]
    public async Task Status_and_unlock_round_trip_over_a_real_pipe()
    {
        string pipe = "BackMaster.Test." + Guid.NewGuid().ToString("N");
        var status = new ServiceStatus(true, EnforcementMode.Scheduled, DateTimeOffset.UtcNow, "Europe/Sofia", 52, "test");
        var handler = new RequestHandler(() => status, () => PhraseVerifier.Create("правилна фраза", 100_000), new AttemptThrottle());
        using var stop = new CancellationTokenSource();
        var server = PipeServer.RunAsync(pipe, handler.HandleLine, null, stop.Token);

        var client = new PipeClient(pipe, requireService: false);
        Assert.Equal(status, (await client.StatusAsync())!.Status);
        Assert.Equal(UnlockResult.Accepted, (await client.UnlockAsync("правилна фраза"))!.Unlock);
        Assert.Equal(UnlockResult.Rejected, (await client.UnlockAsync("грешна фраза"))!.Unlock);

        // Several clients at once.
        var many = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.StatusAsync()));
        Assert.All(many, r => Assert.True(r!.Ok));

        stop.Cancel();
        await server;
    }

    [Fact]
    public async Task A_pipe_not_owned_by_a_service_is_not_trusted()
    {
        // This test process is in the user's session, not session 0, exactly like a
        // student's program trying to impersonate the service.
        string pipe = "BackMaster.Test." + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var server = PipeServer.RunAsync(pipe, (_, _) => ServiceProtocol.Encode(new ServiceResponse(true, Unlock: UnlockResult.Accepted)), null, stop.Token);

        Assert.Null(await new PipeClient(pipe, requireService: true).UnlockAsync("phrase sent to an impostor"));

        stop.Cancel();
        await server;
    }

    [Fact]
    public async Task Saving_over_a_real_pipe_needs_the_token_from_the_phrase()
    {
        string pipe = "BackMaster.Test." + Guid.NewGuid().ToString("N");
        var status = new ServiceStatus(true, EnforcementMode.Scheduled, DateTimeOffset.UtcNow, "Europe/Sofia", 52, "test");
        ClassroomPolicy? saved = null;
        PipeCaller? seen = null;
        var handler = new RequestHandler(() => status, () => PhraseVerifier.Create("правилна фраза", 100_000), new AttemptThrottle(),
            phraseWasSet: () => true, save: (policy, _) => saved = policy);
        using var stop = new CancellationTokenSource();
        var server = PipeServer.RunAsync(pipe, (line, caller) => { seen = caller; return handler.HandleLine(line, caller); }, null, stop.Token);

        var client = new PipeClient(pipe, requireService: false);
        string json = PolicyLoader.Serialize(ClassroomPolicy.Default with { Access = new AccessSection("Ctrl+Alt+F7") });

        Assert.Equal(SaveResult.Unauthorized, (await client.SaveAsync(null, json, null))!.Save);
        Assert.Null(saved);

        string? token = (await client.UnlockAsync("правилна фраза"))!.Token;
        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal(SaveResult.Saved, (await client.SaveAsync(token, json, null))!.Save);
        Assert.Equal("Ctrl+Alt+F7", saved!.Access.Hotkey);

        // The service identified this test process; it runs elevated only if the test run is.
        Assert.NotNull(seen);
        Assert.Equal(Elevation.IsElevated, seen!.IsElevated);

        stop.Cancel();
        await server;
    }

    [Fact]
    public async Task No_server_means_null_not_an_exception()
    {
        Assert.Null(await new PipeClient("BackMaster.Test.nobody", requireService: false).SendAsync(new ServiceRequest(Commands.Status), TimeSpan.FromMilliseconds(300)));
    }
}
