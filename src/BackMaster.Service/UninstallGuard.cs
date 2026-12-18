using BackMaster.Platform;

namespace BackMaster.Service;

/// <summary>
/// Keeps the MSI's "uninstall allowed" flag honest. The MSI refuses to uninstall unless
/// <c>HKLM\SOFTWARE\BackMaster\Guard\AllowUninstall</c> is 1, and only this service may set
/// it, for 15 minutes after the teacher's phrase was accepted. This worker:
/// <list type="bullet">
/// <item>on start, writes the value as 0 (so it always exists and cannot be stood in for on
/// the msiexec command line) and locks the key to SYSTEM, whether or not a phrase is set yet;</item>
/// <item>every second, resets a 1 the service did not open itself (someone seized the key in
/// regedit) and closes a window whose 15 minutes are over;</item>
/// <item>every minute, puts the key's owner and permissions back.</item>
/// </list>
/// A restart closes any open window, because the window lives in this process's memory.
/// </summary>
public sealed class UninstallGuard : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RelockEvery = TimeSpan.FromMinutes(1);

    private readonly ServiceOptions _options;
    private readonly PhraseMarker _marker;
    private readonly ILogger<UninstallGuard> _log;
    private DateTimeOffset _lastLock = DateTimeOffset.MinValue;
    private bool _warnedLock;

    public UninstallGuard(ServiceOptions options, PhraseMarker marker, ILogger<UninstallGuard> log)
    {
        _options = options;
        _marker = marker;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Only the installed service guards the real registry key; console test runs do not.
        if (!_options.Harden) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _lastLock >= RelockEvery)
            {
                _lastLock = now;
                LockKey();
            }
            Check(now);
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

    private void LockKey()
    {
        try
        {
            _marker.LockKey();
            _warnedLock = false;
        }
        catch (Exception e)
        {
            if (!_warnedLock) _log.LogWarning(e, "Could not lock the BackMaster Guard registry key.");
            _warnedLock = true;
        }
    }

    private void Check(DateTimeOffset now)
    {
        try
        {
            switch (_marker.EnforceUninstallWindow(now))
            {
                case UninstallCheck.Expired:
                    _log.LogInformation("The uninstall window has closed.");
                    break;
                case UninstallCheck.Forged:
                    _log.LogWarning("Someone other than the service tried to allow uninstalling BackMaster (the Guard registry key was changed); it was reset.");
                    LockKey();
                    break;
            }
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Could not check the uninstall flag.");
        }
    }
}
