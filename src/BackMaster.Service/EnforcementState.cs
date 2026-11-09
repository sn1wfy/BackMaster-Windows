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
        }
    }
}
