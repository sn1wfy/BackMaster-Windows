using BackMaster.Core.Policy;

namespace BackMaster.Platform;

/// <summary>What <see cref="PolicyGuard.Repair"/> had to fix. <paramref name="Tampering"/> is
/// true when policy.json was deleted or changed by someone other than the service.</summary>
public sealed record PolicyRepair(string Message, bool Tampering);

/// <summary>
/// Stops students deleting or rewriting policy.json, even when they are local administrators.
/// <list type="bullet">
/// <item>While the service runs it keeps policy.json, its backup and the shipped default open
/// without delete or write sharing. Windows then refuses to delete, rename or overwrite them
/// ("the file is open in BackMaster.Service"), whatever the file's permissions or owner, so
/// taking ownership and granting full control no longer helps.</item>
/// <item>The service keeps its own copy of the last saved policy in the SYSTEM-only private
/// folder. If policy.json goes missing or differs from that copy (for example it was changed
/// while the service was killed or Windows was in Safe Mode), the copy is written back before
/// the changed file is ever loaded.</item>
/// </list>
/// Only the service writes the policy, through <see cref="Save"/>, after the phrase check.
/// The verifier is deliberately not held open, so <c>Remove-BackMaster.ps1 -ResetPhrase</c>
/// still works while the service runs.
/// </summary>
public sealed class PolicyGuard : IDisposable
{
    private readonly DataPaths _paths;
    private readonly bool _harden;
    private readonly object _gate = new();
    private readonly Dictionary<string, FileStream> _holds = new(StringComparer.OrdinalIgnoreCase);

    public PolicyGuard(DataPaths paths, bool harden)
    {
        _paths = paths;
        _harden = harden;
    }

    /// <summary>Writes an authorised change (policy, backup and optional new verifier).</summary>
    public void Save(PolicyChange change)
    {
        lock (_gate)
        {
            Release();
            try
            {
                PolicyStore.Apply(_paths, change, _harden);
            }
            finally
            {
                Hold();
            }
        }
    }

    /// <summary>
    /// Makes policy.json match the service's copy and holds the files open again. Call it on
    /// start and on every enforcement pass, before the policy is (re)loaded. Returns null
    /// when nothing needed fixing.
    /// </summary>
    public PolicyRepair? Repair()
    {
        lock (_gate)
        {
            string? current = TryRead(_paths.PolicyFile);
            string? backup = ValidOrNull(TryRead(_paths.PolicyBackupFile));
            PolicyRepair? result = null;

            if (backup is null)
            {
                // First start after install or upgrade, or the copy itself was removed: adopt
                // policy.json if it is usable, otherwise the shipped default.
                string truth = ValidOrNull(current) ?? DefaultPolicyText();
                result = current switch
                {
                    null => new PolicyRepair($"Created {_paths.PolicyFile} from the default policy.", Tampering: false),
                    _ when current != truth => new PolicyRepair($"{_paths.PolicyFile} was unreadable and there was no saved copy; replaced it with the default policy.", Tampering: true),
                    _ => null,
                };
                Write(truth, writePolicy: current != truth);
            }
            else if (current != backup)
            {
                result = current is null
                    ? new PolicyRepair($"{_paths.PolicyFile} was deleted; restored the last saved settings.", Tampering: true)
                    : new PolicyRepair($"{_paths.PolicyFile} was changed outside the settings window; restored the last saved settings.", Tampering: true);
                Write(backup, writePolicy: true, writeBackup: false);
            }

            Hold();
            return result;
        }
    }

    public void Dispose()
    {
        lock (_gate) Release();
    }

    private void Write(string json, bool writePolicy, bool writeBackup = true)
    {
        if (!writePolicy && !writeBackup) return;
        Release();
        try
        {
            if (_harden) SecureFiles.EnsureDataDirectories(_paths);
            else Directory.CreateDirectory(_paths.PrivateDir);
            if (writeBackup) SecureFiles.WriteAtomic(_paths.PolicyBackupFile, json);
            if (writePolicy) SecureFiles.WriteAtomic(_paths.PolicyFile, json);
        }
        finally
        {
            Hold();
        }
    }

    /// <summary>
    /// Opens each file for reading and shares only reading. Others (the tray, Notepad) can
    /// still read it; nobody can delete, rename or write it until the handle is closed.
    /// Files already held stay held; ones that could not be opened before are tried again.
    /// </summary>
    private void Hold()
    {
        foreach (string path in new[] { _paths.PolicyFile, _paths.PolicyBackupFile, DataPaths.ShippedDefaultPolicy })
        {
            if (_holds.ContainsKey(path)) continue;
            try
            {
                _holds[path] = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Missing or not openable now; the next pass tries again.
            }
        }
    }

    private void Release()
    {
        foreach (var hold in _holds.Values) hold.Dispose();
        _holds.Clear();
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ValidOrNull(string? json)
    {
        if (json is null) return null;
        try
        {
            PolicyLoader.Parse(json);
            return json;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static string DefaultPolicyText() =>
        ValidOrNull(TryRead(DataPaths.ShippedDefaultPolicy)) ?? PolicyLoader.Serialize(ClassroomPolicy.Default);
}
