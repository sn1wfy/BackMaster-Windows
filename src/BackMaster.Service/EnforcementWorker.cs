using BackMaster.Core.Filtering;
using BackMaster.Core.Policy;
using BackMaster.Core.Scheduling;
using BackMaster.Core.Security;
using BackMaster.Platform;

namespace BackMaster.Service;

/// <summary>
/// Every few seconds: reload policy.json if it changed, decide whether a lesson is on,
/// and make the hosts file match. Re-applying each tick also repairs manual edits.
/// When the service stops (including uninstall) the block is lifted.
/// </summary>
public sealed class EnforcementWorker : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

    // How often the folder, file and service locks are put back, so a student who takes
    // ownership and loosens them does not keep that until the next restart.
    private static readonly TimeSpan RelockEvery = TimeSpan.FromMinutes(1);

    private readonly ServiceOptions _options;
    private readonly EnforcementState _state;
    private readonly ILogger<EnforcementWorker> _log;
    private readonly HostsFileWriter _hosts;
    private readonly PhraseMarker _marker;
    private readonly PolicyGuard _guard;
    private DateTimeOffset _lastRelock;
    private int _persistedLearnedCount = -1;

    private ClassroomPolicy _policy = ClassroomPolicy.Default;
    private ClassSchedule _schedule = PolicyLoader.ToSchedule(ClassroomPolicy.Default);
    private IReadOnlyList<string> _domains = PolicyLoader.BlockedDomains(ClassroomPolicy.Default);
    private BlockMatcher _matcher = BlockMatcher.From(ClassroomPolicy.Default);
    private ProcessBlockList _apps = ProcessBlockList.From(ClassroomPolicy.Default);
    private DateTime _policyStamp = DateTime.MinValue;
    private string? _policyError;
    private bool? _lastEnforce;

    public EnforcementWorker(ServiceOptions options, EnforcementState state, PhraseMarker marker, PolicyGuard guard,
                             ILogger<EnforcementWorker> log)
    {
        _options = options;
        _state = state;
        _marker = marker;
        _guard = guard;
        _log = log;
        _hosts = new HostsFileWriter(options.Paths.HostsFile);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        PrepareDataDirectory();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                RunOnce(DateTimeOffset.UtcNow);
            }
            catch (Exception e)
            {
                _log.LogError(e, "Enforcement pass failed; retrying in {Tick}.", Tick);
            }
            try
            {
                await Task.Delay(Tick, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            if (_hosts.Apply(Array.Empty<string>())) _log.LogInformation("Service stopping: website block lifted.");
        }
        catch (Exception e)
        {
            _log.LogError(e, "Could not lift the website block while stopping.");
        }
    }

    private void PrepareDataDirectory()
    {
        var paths = _options.Paths;
        try
        {
            if (_options.Harden) Relock();
            else Directory.CreateDirectory(paths.PrivateDir);
            _lastRelock = DateTimeOffset.UtcNow;

            GuardPolicyFile();
            LoadLearnedDomains();
            if (PhraseVerifier.IsWellFormed(PolicyStore.ReadVerifier(paths)))
            {
                // Record (and re-lock) the marker on every start, so upgraded machines get it
                // and a loosened registry key does not stay loosened.
                try
                {
                    _marker.Set();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    _log.LogWarning(e, "Could not record that an unlock phrase is set.");
                }
            }
            else if (_marker.IsSet)
                _log.LogError("The unlock phrase was set on this PC, but its verifier is missing or damaged. Settings stay locked until the phrase is reset with Remove-BackMaster.ps1 -ResetPhrase.");
            else
                _log.LogWarning("No unlock phrase is set. Open \"BackMaster Settings (Administrator)\" from the Start menu to set one.");
        }
        catch (Exception e)
        {
            _log.LogError(e, "Could not prepare {DataDir}; using the built-in default policy.", paths.DataDir);
        }
    }

    /// <summary>
    /// Locks the program's own install folder the way Windows locks its system files:
    /// owned by TrustedInstaller, with Administrators cut to read and execute, so a student
    /// cannot drag <c>C:\Program Files\BackMaster</c> to the Recycle Bin even as a local
    /// administrator. Reapplied every start, so a cleared ACL does not last. Confined to a
    /// real per-machine install under Program Files, so running the service from a build
    /// output never locks a developer's bin folder. SYSTEM keeps full control, so uninstall
    /// and upgrade still work.
    /// </summary>
    private void ProtectInstallDirectory()
    {
        if (!Elevation.IsElevated) return;
        string installDir = AppContext.BaseDirectory;
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (programFiles.Length == 0 ||
            !installDir.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            SecureFiles.LockInstallDirectory(installDir);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Could not protect {InstallDir} from deletion.", installDir);
        }
    }

    /// <summary>
    /// Leaves stopping, disabling and deleting the service to SYSTEM alone (see
    /// <see cref="ServiceLock"/>). Reapplied on every start. Only when running as the
    /// installed service, so a console test run never touches the real service.
    /// </summary>
    private void LockServiceControls()
    {
        if (!SecureFiles.RunningAsSystem) return;
        if (ServiceLock.Apply(ServiceLock.ServiceName) is { } error)
            _log.LogWarning("Could not lock the service controls: {Error}", error);
    }

    /// <summary>Puts back the data folder, install folder and service control locks.</summary>
    private void Relock()
    {
        SecureFiles.EnsureDataDirectories(_options.Paths);
        ProtectInstallDirectory();
        LockServiceControls();
    }

    /// <summary>
    /// Restores policy.json if it was deleted or changed behind the service's back, and keeps
    /// it held open so that it cannot be. Runs before every reload, so a planted policy is
    /// never loaded.
    /// </summary>
    private void GuardPolicyFile()
    {
        if (_guard.Repair() is not { } repair) return;
        if (repair.Tampering) _log.LogWarning("{Repair}", repair.Message);
        else _log.LogInformation("{Repair}", repair.Message);
    }

    /// <summary>Reads hosts learned on earlier runs, so a suffix rule keeps its block across restarts.</summary>
    private void LoadLearnedDomains()
    {
        try
        {
            if (!File.Exists(_options.Paths.LearnedDomainsFile)) return;
            var hosts = File.ReadAllLines(_options.Paths.LearnedDomainsFile)
                .Select(l => l.Trim()).Where(l => l.Length > 0);
            _state.SeedLearned(hosts);
            _persistedLearnedCount = _state.LearnedDomains.Count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(e, "Could not read the learned-domains file; starting with none.");
        }
    }

    /// <summary>Writes the learned set back only when it has grown, so disk writes stay rare.</summary>
    private void PersistLearnedIfChanged()
    {
        var learned = _state.LearnedDomains;
        if (learned.Count == _persistedLearnedCount) return;
        try
        {
            SecureFiles.WriteAtomic(_options.Paths.LearnedDomainsFile, string.Join("\n", learned.OrderBy(h => h, StringComparer.Ordinal)));
            _persistedLearnedCount = learned.Count;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug("Could not persist learned domains: {Error}", e.Message);
        }
    }

    private void RunOnce(DateTimeOffset now)
    {
        if (_options.Harden && now - _lastRelock >= RelockEvery)
        {
            _lastRelock = now;
            try
            {
                Relock();
            }
            catch (Exception e)
            {
                _log.LogWarning(e, "Could not put the BackMaster permission locks back.");
            }
        }
        GuardPolicyFile();
        ReloadPolicyIfChanged();
        var decision = _schedule.Evaluate(now);
        // Suffix rules ("*.ai") are enforced by sinkholing each host the DnsWatcher has seen,
        // merged in only while a suffix rule is actually in force.
        IReadOnlyCollection<string> wanted = !decision.Enforce
            ? Array.Empty<string>()
            : _matcher.HasSuffixRules
                ? _domains.Concat(_state.LearnedDomains).Distinct(StringComparer.Ordinal).ToArray()
                : _domains;
        bool changed = _hosts.Apply(wanted);
        PersistLearnedIfChanged();

        if (_lastEnforce != decision.Enforce)
        {
            _log.LogInformation("Enforcement {State}: {Reason} {Count} domains blocked. Next change: {Next}.",
                decision.Enforce ? "ON" : "OFF", decision.Reason, wanted.Count, decision.NextChangeUtc?.ToString("u") ?? "none");
            _lastEnforce = decision.Enforce;
        }
        else if (changed)
        {
            _log.LogWarning("The hosts file did not match the policy and was corrected.");
        }
        _state.Update(_policy, decision, _matcher, _apps, wanted.Count, _policyError);
    }

    private void ReloadPolicyIfChanged()
    {
        string file = _options.Paths.PolicyFile;
        var stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
        if (stamp == _policyStamp) return;
        _policyStamp = stamp;

        try
        {
            var policy = PolicyStore.LoadOrDefault(_options.Paths);
            _schedule = PolicyLoader.ToSchedule(policy);
            _domains = PolicyLoader.BlockedDomains(policy);
            _matcher = BlockMatcher.From(policy);
            _apps = ProcessBlockList.From(policy);
            _policy = policy;
            _policyError = null;
            _log.LogInformation("Policy loaded: mode {Mode}, {Periods} periods in {Zone}, {Domains} domains.",
                policy.Schedule.Mode, _schedule.Windows.Count, policy.Schedule.TimeZone, _domains.Count);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Keep enforcing the last good policy rather than failing open.
            _policyError = e.Message;
            _log.LogError("policy.json could not be loaded; keeping the previous policy. {Error}", e.Message);
        }
    }
}
