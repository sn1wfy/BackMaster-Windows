using System.ComponentModel;
using System.Diagnostics;
using BackMaster.Core.Filtering;

namespace BackMaster.Service;

/// <summary>
/// Closes blocked programs — games and their launchers — the moment they appear.
/// Virtual-machine software is deliberately not on the default list. The list comes from
/// policy.json and, unlike the website block, applies at all times except AlwaysOff mode,
/// so a student cannot simply wait for the lesson to end. Running as LocalSystem, it can end
/// a program started by any signed-in user; a fixed set of critical Windows processes is
/// never touched (see <see cref="ProcessBlockList"/>).
/// </summary>
public sealed class AppGuard : BackgroundService
{
    // Short, so a game is gone almost as soon as its window appears, without busy-spinning.
    private static readonly TimeSpan Sweep = TimeSpan.FromMilliseconds(1500);

    private readonly EnforcementState _state;
    private readonly ILogger<AppGuard> _log;

    // Log each program the first time it is closed, so the Event Log is not flooded while a
    // student keeps relaunching the same game.
    private readonly HashSet<string> _logged = new(StringComparer.OrdinalIgnoreCase);

    public AppGuard(EnforcementState state, ILogger<AppGuard> log)
    {
        _state = state;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("Watching for blocked programs.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                SweepOnce();
            }
            catch (Exception e)
            {
                _log.LogError(e, "A blocked-program sweep failed; retrying in {Sweep}.", Sweep);
            }
            try
            {
                await Task.Delay(Sweep, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void SweepOnce()
    {
        var blocklist = _state.ActiveApps;
        if (blocklist.Count == 0) return;

        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string name;
                try
                {
                    name = process.ProcessName;
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                {
                    continue; // exited between enumeration and read, or not inspectable
                }

                if (blocklist.Blocks(name)) Terminate(process, name);
            }
        }
    }

    private void Terminate(Process process, string name)
    {
        try
        {
            // Kill the whole tree, so a launcher cannot leave its game running behind it.
            process.Kill(entireProcessTree: true);
            if (_logged.Add(name))
                _log.LogInformation("Closed blocked program {Program}.", name);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // Already exiting, or momentarily unkillable; the next sweep will catch it.
        }
    }
}
