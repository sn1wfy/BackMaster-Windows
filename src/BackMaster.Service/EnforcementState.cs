using BackMaster.Core.Filtering;
using BackMaster.Core.Ipc;
using BackMaster.Core.Policy;
using BackMaster.Core.Scheduling;

namespace BackMaster.Service;

/// <summary>The latest policy and decision, shared between the enforcement loop and the pipe.</summary>
public sealed class EnforcementState
{
    private readonly object _gate = new();
    private ServiceStatus _status = new(false, EnforcementMode.Scheduled, null, ClassSchedule.DefaultTimeZoneId, 0, "Starting.");

    private BlockMatcher _active = BlockMatcher.Empty;
    private ProcessBlockList _apps = ProcessBlockList.Empty;
    private ReportingSection _reporting = ReportingSection.Default;

    // Hosts discovered at runtime because they matched a suffix rule (e.g. "*.ai"). The hosts
    // file cannot wildcard, so each one is learned when first looked up and then sinkholed.
    private readonly HashSet<string> _learned = new(StringComparer.Ordinal);
    private const int MaxLearned = 5000;

    public ServiceStatus Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary>The names blocked right now; empty outside lessons.</summary>
    public BlockMatcher ActiveBlocks
    {
        get { lock (_gate) return _active; }
    }

    /// <summary>
    /// The programs to terminate right now. Unlike <see cref="ActiveBlocks"/> this does not
    /// follow the timetable: it is the full list whenever enforcement is not turned off, and
    /// empty only in AlwaysOff mode.
    /// </summary>
    public ProcessBlockList ActiveApps
    {
        get { lock (_gate) return _apps; }
    }

    /// <summary>The check-in configuration from the current policy.</summary>
    public ReportingSection Reporting
    {
        get { lock (_gate) return _reporting; }
    }

    /// <summary>A snapshot of the hosts learned from suffix rules, to merge into the block.</summary>
    public IReadOnlyCollection<string> LearnedDomains
    {
        get { lock (_gate) return _learned.ToArray(); }
    }

    /// <summary>
    /// Records a host discovered through a suffix rule. Returns true only the first time a
    /// host is seen, so the caller can rewrite the hosts file just once per new host.
    /// </summary>
    public bool Learn(string host)
    {
        lock (_gate)
        {
            if (_learned.Count >= MaxLearned || !_learned.Add(host)) return false;
            return true;
        }
    }

    /// <summary>Replaces the learned set, e.g. from the file loaded at startup.</summary>
    public void SeedLearned(IEnumerable<string> hosts)
    {
        lock (_gate)
        {
            _learned.Clear();
            foreach (var h in hosts)
            {
                if (_learned.Count >= MaxLearned) break;
                _learned.Add(h);
            }
        }
    }

    public void Update(ClassroomPolicy policy, ScheduleDecision decision, BlockMatcher matcher,
                       ProcessBlockList apps, int blockedCount, string? policyError)
    {
        var status = new ServiceStatus(decision.Enforce, policy.Schedule.Mode, decision.NextChangeUtc,
            policy.Schedule.TimeZone, blockedCount, decision.Reason, policyError);
        bool appsActive = policy.Schedule.Mode != EnforcementMode.AlwaysOff;
        lock (_gate)
        {
            _status = status;
            _active = decision.Enforce ? matcher : BlockMatcher.Empty;
            _apps = appsActive ? apps : ProcessBlockList.Empty;
            _reporting = policy.Reporting ?? ReportingSection.Default;
        }
    }
}
