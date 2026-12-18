using System.Security.Cryptography;
using BackMaster.Core.Filtering;
using BackMaster.Core.Policy;
using BackMaster.Core.Security;

namespace BackMaster.Core.Ipc;

/// <summary>
/// The service's side of the protocol, independent of the pipe so it can be tested.
/// An accepted phrase earns a random, short-lived token, and saving settings needs that
/// token: the service is the only writer of the settings, so neither Windows administrator
/// rights nor a hand-made file can change them without the phrase. The one exception is
/// first-time setup: while no phrase has ever been set on this PC, an elevated caller may
/// save, and only together with a new phrase.
/// </summary>
public sealed class RequestHandler
{
    /// <summary>How long a token stays valid after it was issued or last used.</summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(30);

    private readonly Func<ServiceStatus> _status;
    private readonly Func<string?> _loadVerifier;
    private readonly AttemptThrottle _throttle;
    private readonly Func<DateTimeOffset> _clock;
    private readonly AttemptFeed? _attempts;
    private readonly Func<bool> _phraseWasSet;
    private readonly Action<ClassroomPolicy, string?>? _save;
    private readonly Action? _allowUninstall;

    private readonly object _tokenGate = new();
    private readonly Dictionary<string, DateTimeOffset> _tokens = new(StringComparer.Ordinal);

    /// <param name="loadVerifier">Reads the stored verifier, or returns null if none is set.</param>
    /// <param name="phraseWasSet">
    /// Whether a phrase has ever been set on this PC, recorded separately from the verifier.
    /// When it is true and the verifier is missing, the verifier was removed on purpose, so
    /// the handler reports <see cref="UnlockResult.Tampered"/> instead of offering first-time setup.
    /// </param>
    /// <param name="save">Writes an already validated policy and, when not null, a new verifier. Throws on failure.</param>
    public RequestHandler(Func<ServiceStatus> status, Func<string?> loadVerifier, AttemptThrottle throttle,
                          Func<DateTimeOffset>? clock = null, AttemptFeed? attempts = null,
                          Func<bool>? phraseWasSet = null, Action<ClassroomPolicy, string?>? save = null,
                          Action? allowUninstall = null)
    {
        _attempts = attempts;
        _status = status ?? throw new ArgumentNullException(nameof(status));
        _loadVerifier = loadVerifier ?? throw new ArgumentNullException(nameof(loadVerifier));
        _throttle = throttle ?? throw new ArgumentNullException(nameof(throttle));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _phraseWasSet = phraseWasSet ?? (() => false);
        _save = save;
        _allowUninstall = allowUninstall;
    }

    public string HandleLine(string line) => HandleLine(line, PipeCaller.Unknown);

    public string HandleLine(string line, PipeCaller caller)
    {
        var request = line.Length <= ServiceProtocol.MaxRequestChars ? ServiceProtocol.Decode<ServiceRequest>(line) : null;
        return ServiceProtocol.Encode(request is null ? new ServiceResponse(false, "Malformed request.") : Handle(request, caller));
    }

    public ServiceResponse Handle(ServiceRequest request) => Handle(request, PipeCaller.Unknown);

    public ServiceResponse Handle(ServiceRequest request, PipeCaller caller) => request.Command switch
    {
        Commands.Status => Status(request.After),
        Commands.Unlock => Unlock(request.Phrase),
        Commands.Save => Save(request, caller ?? PipeCaller.Unknown),
        Commands.AllowUninstall => AllowUninstall(request),
        _ => new ServiceResponse(false, $"Unknown command '{request.Command}'."),
    };

    /// <summary>
    /// The status, plus the blocked attempts after the caller's cursor. A caller without a
    /// cursor gets only the current cursor, so it does not replay attempts from before it started.
    /// </summary>
    private ServiceResponse Status(long? after)
    {
        if (_attempts is null) return new ServiceResponse(true, Status: _status());
        long cursor = _attempts.Cursor;
        var attempts = after is long a ? _attempts.After(a) : Array.Empty<BlockedAttempt>();
        return new ServiceResponse(true, Status: _status(), Attempts: attempts, Cursor: attempts.Count > 0 ? attempts[^1].Id : cursor);
    }

    private ServiceResponse Unlock(string? phrase)
    {
        var now = _clock();
        if (!_throttle.TryBegin(now, out var wait))
            return new ServiceResponse(false, Unlock: UnlockResult.LockedOut, RetryAfterSeconds: Seconds(wait));

        string? verifier = _loadVerifier();
        if (!PhraseVerifier.IsWellFormed(verifier))
            return new ServiceResponse(false, Unlock: _phraseWasSet() ? UnlockResult.Tampered : UnlockResult.NotConfigured);

        // An empty phrase (pressing "Отвори" on an empty box to start first-time setup on a
        // PC that already has one) is not a guess, so it does not count toward the lockout.
        if (string.IsNullOrWhiteSpace(phrase))
            return new ServiceResponse(false, Unlock: UnlockResult.Rejected);

        if (PhraseVerifier.Verify(phrase, verifier))
        {
            _throttle.RecordSuccess();
            return new ServiceResponse(true, Unlock: UnlockResult.Accepted, Token: IssueToken(now));
        }

        var lockout = _throttle.RecordFailure(now);
        return lockout > TimeSpan.Zero
            ? new ServiceResponse(false, Unlock: UnlockResult.LockedOut, RetryAfterSeconds: Seconds(lockout))
            : new ServiceResponse(false, Unlock: UnlockResult.Rejected);
    }

    private ServiceResponse Save(ServiceRequest request, PipeCaller caller)
    {
        if (_save is null) return new ServiceResponse(false, "Saving is not available here.", Save: SaveResult.Failed);

        var now = _clock();
        bool hasToken = request.Token is { Length: > 0 } token && UseToken(token, now);
        if (!hasToken)
        {
            // First-time setup only: no usable verifier, none was ever set, and the caller is
            // elevated (the Start-menu shortcut). A missing verifier after a phrase was set is
            // tampering, and that never opens this door.
            bool firstRun = caller.IsElevated && !_phraseWasSet() && !PhraseVerifier.IsWellFormed(_loadVerifier());
            if (!firstRun) return new ServiceResponse(false, "Not authorised: unlock with the phrase first.", Save: SaveResult.Unauthorized);
            if (request.Verifier is null) return Invalid("First-time setup must set a phrase.");
        }

        if (request.Verifier is not null && !PhraseVerifier.IsWellFormed(request.Verifier))
            return Invalid("The new phrase verifier is malformed.");
        if (string.IsNullOrWhiteSpace(request.PolicyJson))
            return Invalid("No settings were sent.");

        ClassroomPolicy policy;
        try
        {
            policy = PolicyLoader.Parse(request.PolicyJson); // parses and validates
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException)
        {
            return Invalid(e.Message);
        }

        try
        {
            _save(policy, request.Verifier);
        }
        catch (Exception e)
        {
            return new ServiceResponse(false, e.Message, Save: SaveResult.Failed);
        }

        // A new phrase ends every other unlocked session.
        if (request.Verifier is not null) RevokeTokensExcept(hasToken ? request.Token : null);
        return new ServiceResponse(true, Save: SaveResult.Saved);
    }

    /// <summary>
    /// Writes the "uninstall is allowed" flag the MSI checks, but only for a caller holding a
    /// valid unlock token. A student-administrator has no token (they do not know the phrase),
    /// so a bare "msiexec /x" stays blocked.
    /// </summary>
    private ServiceResponse AllowUninstall(ServiceRequest request)
    {
        if (_allowUninstall is null) return new ServiceResponse(false, "Uninstall authorisation is not available here.");
        var now = _clock();
        bool hasToken = request.Token is { Length: > 0 } token && UseToken(token, now);
        if (!hasToken) return new ServiceResponse(false, "Not authorised: unlock with the phrase first.");
        try
        {
            _allowUninstall();
        }
        catch (Exception e)
        {
            return new ServiceResponse(false, e.Message);
        }
        return new ServiceResponse(true);
    }

    private static ServiceResponse Invalid(string why) => new(false, why, Save: SaveResult.Invalid);

    private string IssueToken(DateTimeOffset now)
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (_tokenGate)
        {
            Prune(now);
            _tokens[token] = now + TokenLifetime;
        }
        return token;
    }

    /// <summary>True if the token is current; using it extends its life.</summary>
    private bool UseToken(string token, DateTimeOffset now)
    {
        lock (_tokenGate)
        {
            Prune(now);
            if (!_tokens.ContainsKey(token)) return false;
            _tokens[token] = now + TokenLifetime;
            return true;
        }
    }

    private void RevokeTokensExcept(string? keep)
    {
        lock (_tokenGate)
        {
            foreach (string t in _tokens.Keys.Where(t => t != keep).ToList()) _tokens.Remove(t);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var expired in _tokens.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
            _tokens.Remove(expired);
    }

    private static int Seconds(TimeSpan t) => (int)Math.Ceiling(t.TotalSeconds);
}
