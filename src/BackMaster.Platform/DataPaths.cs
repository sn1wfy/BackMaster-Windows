namespace BackMaster.Platform;

/// <summary>
/// Where BackMaster keeps machine-wide state. The service can be pointed elsewhere for
/// testing; the tray and the elevated helper always use the real locations.
/// </summary>
public sealed record DataPaths(string DataDir, string HostsFile)
{
    public static DataPaths Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "BackMaster"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts"));

    /// <summary>Readable by all users, writable by Administrators.</summary>
    public string PolicyFile => Path.Combine(DataDir, "policy.json");

    /// <summary>Only SYSTEM and Administrators can read anything in here.</summary>
    public string PrivateDir => Path.Combine(DataDir, "private");

    public string VerifierFile => Path.Combine(PrivateDir, "unlock.verifier");

    /// <summary>
    /// The service's own copy of the last saved policy. policy.json is restored from it when
    /// it is deleted or changed by anyone else (see <see cref="PolicyGuard"/>).
    /// </summary>
    public string PolicyBackupFile => Path.Combine(PrivateDir, "policy.backup.json");

    /// <summary>Hosts learned at runtime from suffix rules (e.g. "*.ai"), so they survive a restart.</summary>
    public string LearnedDomainsFile => Path.Combine(PrivateDir, "learned-domains.txt");

    /// <summary>The default policy shipped next to the executables.</summary>
    public static string ShippedDefaultPolicy => Path.Combine(AppContext.BaseDirectory, "config", "policy.default.json");
}
