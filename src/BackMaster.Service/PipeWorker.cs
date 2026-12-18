using BackMaster.Core.Filtering;
using BackMaster.Core.Ipc;
using BackMaster.Core.Security;
using BackMaster.Platform;

namespace BackMaster.Service;

/// <summary>
/// Answers the tray: status (with blocked attempts for the fox), unlock-phrase checks, and
/// saving settings. The service is the only writer of policy.json and the verifier, and it
/// writes only for a caller that unlocked with the phrase (or an elevated first-time setup).
/// </summary>
public sealed class PipeWorker : BackgroundService
{
    private readonly ServiceOptions _options;
    private readonly RequestHandler _handler;
    private readonly ILogger<PipeWorker> _log;

    public PipeWorker(ServiceOptions options, EnforcementState state, AttemptThrottle throttle, AttemptFeed attempts,
                      PhraseMarker marker, PolicyGuard guard, ILogger<PipeWorker> log)
    {
        _options = options;
        _log = log;
        _handler = new RequestHandler(() => state.Status, () => PolicyStore.ReadVerifier(options.Paths), throttle,
            attempts: attempts,
            phraseWasSet: () => marker.IsSet,
            save: (policy, verifier) =>
            {
                guard.Save(new PolicyChange(policy, verifier));
                if (verifier is not null) marker.Set();
            },
            allowUninstall: () =>
            {
                marker.AllowUninstall(DateTimeOffset.UtcNow);
                _log.LogWarning("Uninstall authorised with the phrase; allowed for the next {Minutes} minutes.",
                    (int)PhraseMarker.UninstallWindow.TotalMinutes);
            });
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        PipeServer.RunAsync(_options.PipeName, Handle, e => _log.LogWarning("Pipe error: {Error}", e.Message), stoppingToken);

    private string Handle(string line, PipeCaller caller)
    {
        string reply = _handler.HandleLine(line, caller);
        // Log unlock and save outcomes (never the phrase) so guessing and tampering are
        // visible to the admin in the Event Log.
        if (line.Contains("\"unlock\"", StringComparison.Ordinal))
        {
            var r = ServiceProtocol.Decode<ServiceResponse>(reply);
            if (r?.Unlock is UnlockResult.Accepted) _log.LogInformation("Settings unlocked with the phrase.");
            else if (r?.Unlock is UnlockResult.Tampered) _log.LogError("Settings unlock refused: the phrase verifier was removed or damaged after a phrase had been set.");
            else _log.LogWarning("Settings unlock refused: {Result}.", r?.Unlock);
        }
        else if (line.Contains("\"save\"", StringComparison.Ordinal))
        {
            var r = ServiceProtocol.Decode<ServiceResponse>(reply);
            if (r?.Save is SaveResult.Saved) _log.LogInformation("Settings saved through the settings window.");
            else _log.LogWarning("Settings save refused: {Result} {Error}", r?.Save, r?.Error);
        }
        return reply;
    }
}
