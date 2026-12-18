using BackMaster.Core.Policy;
using BackMaster.Core.Security;

namespace BackMaster.Platform;

/// <summary>What the service writes after the settings window's save was authorised.</summary>
/// <param name="Verifier">A new phrase verifier, or null to keep the current phrase.</param>
public sealed record PolicyChange(ClassroomPolicy Policy, string? Verifier);

/// <summary>Loading and saving the policy and the phrase verifier.</summary>
public static class PolicyStore
{
    /// <summary>The installed policy, else the shipped default, else the built-in default.</summary>
    public static ClassroomPolicy LoadOrDefault(DataPaths paths)
    {
        if (File.Exists(paths.PolicyFile)) return PolicyLoader.Load(paths.PolicyFile);
        if (File.Exists(DataPaths.ShippedDefaultPolicy)) return PolicyLoader.Load(DataPaths.ShippedDefaultPolicy);
        return ClassroomPolicy.Default;
    }

    public static string? ReadVerifier(DataPaths paths)
    {
        try
        {
            return File.Exists(paths.VerifierFile) ? File.ReadAllText(paths.VerifierFile).Trim() : null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes a validated change. On a real installation only the service (SYSTEM) can,
    /// because the data folder is read-only to everyone else, administrators included.
    /// </summary>
    public static void Apply(DataPaths paths, PolicyChange change, bool harden = true)
    {
        PolicyLoader.Validate(change.Policy);
        if (change.Verifier is not null && !PhraseVerifier.IsWellFormed(change.Verifier))
            throw new InvalidDataException("The new phrase verifier is malformed.");

        if (harden) SecureFiles.EnsureDataDirectories(paths);
        else Directory.CreateDirectory(paths.PrivateDir);
        string json = PolicyLoader.Serialize(change.Policy);
        // The copy first: if the service is stopped between the two writes, the next start
        // restores policy.json from it instead of treating the new copy as tampered with.
        SecureFiles.WriteAtomic(paths.PolicyBackupFile, json);
        SecureFiles.WriteAtomic(paths.PolicyFile, json);
        if (change.Verifier is not null) SecureFiles.WriteAtomic(paths.VerifierFile, change.Verifier);
    }
}
