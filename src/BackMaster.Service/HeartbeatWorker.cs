using System.Net.Http;
using System.Net.Http.Json;
using BackMaster.Core.Policy;

namespace BackMaster.Service;

/// <summary>
/// The check-in half of tamper detection. While reporting is enabled in policy.json, the
/// service POSTs this PC's name and enforcement status to the teacher's server on an
/// interval. A PC where the service was stopped, deleted or the whole product removed simply
/// stops posting, so it drops off the server's list — that silence is the signal. The reply
/// is ignored; the server is only a place to notice missing PCs, never a way to control them.
///
/// Only the machine name and the enforcement status are sent. Nothing about the signed-in
/// user, their files or their browsing leaves the PC.
/// </summary>
public sealed class HeartbeatWorker : BackgroundService
{
    private readonly EnforcementState _state;
    private readonly ILogger<HeartbeatWorker> _log;
    private readonly HttpClient _http;
    private bool _warnedUnreachable;

    public HeartbeatWorker(EnforcementState state, ILogger<HeartbeatWorker> log)
    {
        _state = state;
        _log = log;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    }

    /// <summary>What a single check-in carries. Machine and status only, by design.</summary>
    public sealed record CheckIn(
        string Machine,
        string Version,
        bool Enforce,
        string Mode,
        string Reason,
        int BlockedDomainCount,
        DateTimeOffset SentUtc);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var reporting = _state.Reporting;
            TimeSpan wait = TimeSpan.FromSeconds(reporting.EffectiveInterval);

            if (reporting is { Enabled: true } && !string.IsNullOrWhiteSpace(reporting.Url))
            {
                await SendAsync(reporting.Url, stoppingToken);
            }
            else
            {
                // Reporting off: check again in a minute in case the policy turns it on.
                wait = TimeSpan.FromMinutes(1);
            }

            try
            {
                await Task.Delay(wait, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task SendAsync(string url, CancellationToken token)
    {
        var s = _state.Status;
        var checkIn = new CheckIn(
            Machine: Environment.MachineName,
            Version: typeof(HeartbeatWorker).Assembly.GetName().Version?.ToString() ?? "0",
            Enforce: s.Enforce,
            Mode: s.Mode.ToString(),
            Reason: s.Reason,
            BlockedDomainCount: s.BlockedDomainCount,
            SentUtc: DateTimeOffset.UtcNow);

        try
        {
            using var response = await _http.PostAsJsonAsync(url, checkIn, token);
            response.EnsureSuccessStatusCode();
            _warnedUnreachable = false;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            // The server being down must never affect enforcement, so a failed check-in is
            // only logged, and only the first time, so a server outage does not flood the log.
            if (!_warnedUnreachable)
            {
                _log.LogWarning("Could not reach the check-in server at {Url}: {Error}", url, e.Message);
                _warnedUnreachable = true;
            }
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
