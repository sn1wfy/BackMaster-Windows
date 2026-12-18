using BackMaster.Core.Filtering;
using BackMaster.Core.Ipc;
using BackMaster.Core.Policy;
using BackMaster.Core.Scheduling;
using BackMaster.Core.Security;
using Xunit;

namespace BackMaster.Core.Tests.Ipc;

public class RequestHandlerTests
{
    private static readonly string Verifier = PhraseVerifier.Create("отвори настройките", 100_000);
    private static readonly ServiceStatus SampleStatus =
        new(true, EnforcementMode.Scheduled, DateTimeOffset.Parse("2026-10-28T10:30:00Z"), "Europe/Sofia", 36, "Inside class period.");

    private DateTimeOffset _now = DateTimeOffset.Parse("2026-10-28T09:05:00Z");

    private RequestHandler Handler(string? verifier = null, AttemptThrottle? throttle = null) =>
        new(() => SampleStatus, () => verifier ?? Verifier, throttle ?? new AttemptThrottle(), () => _now);

    [Fact]
    public void Status_is_returned_over_the_wire_format()
    {
        var response = ServiceProtocol.Decode<ServiceResponse>(Handler().HandleLine("""{"command":"status"}"""));
        Assert.NotNull(response);
        Assert.True(response!.Ok);
        Assert.Equal(SampleStatus, response.Status);
    }

    [Fact]
    public void The_correct_phrase_unlocks()
    {
        var r = Handler().Handle(new ServiceRequest(Commands.Unlock, "отвори настройките"));
        Assert.True(r.Ok);
        Assert.Equal(UnlockResult.Accepted, r.Unlock);
    }

    [Fact]
    public void A_wrong_phrase_is_rejected_then_locked_out()
    {
        var h = Handler(throttle: new AttemptThrottle(2, TimeSpan.FromSeconds(30)));
        Assert.Equal(UnlockResult.Rejected, h.Handle(new ServiceRequest(Commands.Unlock, "грешна фраза")).Unlock);

        var locked = h.Handle(new ServiceRequest(Commands.Unlock, "грешна фраза"));
        Assert.Equal(UnlockResult.LockedOut, locked.Unlock);
        Assert.Equal(30, locked.RetryAfterSeconds);

        // Even the right phrase waits out the lockout, so guessing gains nothing.
        _now = _now.AddSeconds(5);
        var stillLocked = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките"));
        Assert.False(stillLocked.Ok);
        Assert.Equal(25, stillLocked.RetryAfterSeconds);

        _now = _now.AddSeconds(25);
        Assert.True(h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Ok);
    }

    [Fact]
    public void An_empty_phrase_is_refused_without_counting_toward_the_lockout()
    {
        var h = Handler(throttle: new AttemptThrottle(1, TimeSpan.FromSeconds(30)));
        for (int i = 0; i < 5; i++)
            Assert.Equal(UnlockResult.Rejected, h.Handle(new ServiceRequest(Commands.Unlock, "")).Unlock);
        Assert.Equal(UnlockResult.Accepted, h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Unlock);
    }

    [Fact]
    public void An_empty_phrase_starts_first_time_setup_on_a_fresh_pc()
    {
        var h = Handler(verifier: "");
        Assert.Equal(UnlockResult.NotConfigured, h.Handle(new ServiceRequest(Commands.Unlock, "")).Unlock);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plaintext-in-the-file")]
    public void Without_a_valid_verifier_nothing_unlocks(string stored)
    {
        var r = Handler(verifier: stored).Handle(new ServiceRequest(Commands.Unlock, stored));
        Assert.False(r.Ok);
        Assert.Equal(UnlockResult.NotConfigured, r.Unlock);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"command":"format-disk"}""")]
    public void Garbage_and_unknown_commands_are_refused(string line)
    {
        var r = ServiceProtocol.Decode<ServiceResponse>(Handler().HandleLine(line));
        Assert.False(r!.Ok);
        Assert.NotNull(r.Error);
    }

    [Fact]
    public void Oversized_requests_are_refused_without_parsing()
    {
        var huge = "{\"command\":\"unlock\",\"phrase\":\"" + new string('a', ServiceProtocol.MaxRequestChars) + "\"}";
        Assert.False(ServiceProtocol.Decode<ServiceResponse>(Handler().HandleLine(huge))!.Ok);
    }

    // ---- Saving: the service is the only writer, and only for the phrase holder ----

    private static readonly string PolicyJson = PolicyLoader.Serialize(ClassroomPolicy.Default with
    {
        Schedule = ClassroomPolicy.Default.Schedule with { Mode = EnforcementMode.AlwaysOff },
    });
    private static readonly PipeCaller Elevated = new(true);
    private static readonly PipeCaller Student = new(false);

    private readonly List<(ClassroomPolicy Policy, string? Verifier)> _saved = new();
    private string? _stored;
    private bool _phraseWasSet;

    /// <summary>A handler whose verifier store and "phrase was set" marker live in this test.</summary>
    private RequestHandler Saving(string? stored, bool phraseWasSet)
    {
        _stored = stored;
        _phraseWasSet = phraseWasSet;
        return new RequestHandler(() => SampleStatus, () => _stored, new AttemptThrottle(), () => _now,
            phraseWasSet: () => _phraseWasSet,
            save: (policy, verifier) =>
            {
                _saved.Add((policy, verifier));
                if (verifier is not null)
                {
                    _stored = verifier;
                    _phraseWasSet = true;
                }
            });
    }

    private static ServiceRequest SaveRequest(string? token, string? verifier = null, string? json = null) =>
        new(Commands.Save, Token: token, PolicyJson: json ?? PolicyJson, Verifier: verifier);

    [Fact]
    public void The_correct_phrase_returns_a_token_that_allows_saving()
    {
        var h = Saving(Verifier, phraseWasSet: true);
        var unlock = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките"));
        Assert.False(string.IsNullOrEmpty(unlock.Token));

        var r = h.Handle(SaveRequest(unlock.Token), Student);
        Assert.True(r.Ok);
        Assert.Equal(SaveResult.Saved, r.Save);
        Assert.Equal(EnforcementMode.AlwaysOff, Assert.Single(_saved).Policy.Schedule.Mode);
    }

    [Fact]
    public void A_wrong_phrase_returns_no_token()
    {
        var r = Saving(Verifier, phraseWasSet: true).Handle(new ServiceRequest(Commands.Unlock, "грешна фраза"));
        Assert.Null(r.Token);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF")]
    public void Saving_without_a_valid_token_is_refused_even_for_an_elevated_administrator(string? token)
    {
        var r = Saving(Verifier, phraseWasSet: true).Handle(SaveRequest(token, PhraseVerifier.Create("студентска фраза", 100_000)), Elevated);
        Assert.False(r.Ok);
        Assert.Equal(SaveResult.Unauthorized, r.Save);
        Assert.Empty(_saved);
    }

    [Fact]
    public void A_token_expires_after_it_goes_unused()
    {
        var h = Saving(Verifier, phraseWasSet: true);
        string token = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Token!;

        _now += RequestHandler.TokenLifetime - TimeSpan.FromMinutes(1);
        Assert.Equal(SaveResult.Saved, h.Handle(SaveRequest(token)).Save); // use extends it

        _now += RequestHandler.TokenLifetime - TimeSpan.FromMinutes(1);
        Assert.Equal(SaveResult.Saved, h.Handle(SaveRequest(token)).Save);

        _now += RequestHandler.TokenLifetime;
        Assert.Equal(SaveResult.Unauthorized, h.Handle(SaveRequest(token)).Save);
    }

    [Fact]
    public void A_new_phrase_ends_other_unlocked_sessions_but_not_the_one_that_set_it()
    {
        var h = Saving(Verifier, phraseWasSet: true);
        string mine = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Token!;
        string other = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Token!;

        Assert.Equal(SaveResult.Saved, h.Handle(SaveRequest(mine, PhraseVerifier.Create("нова фраза за час", 100_000))).Save);
        Assert.Equal(SaveResult.Saved, h.Handle(SaveRequest(mine)).Save);
        Assert.Equal(SaveResult.Unauthorized, h.Handle(SaveRequest(other)).Save);
    }

    [Fact]
    public void First_time_setup_needs_an_elevated_caller_and_a_new_phrase()
    {
        var h = Saving(stored: null, phraseWasSet: false);
        string verifier = PhraseVerifier.Create("първа учителска фраза", 100_000);

        Assert.Equal(UnlockResult.NotConfigured, h.Handle(new ServiceRequest(Commands.Unlock, "каквото и да е")).Unlock);
        Assert.Equal(SaveResult.Unauthorized, h.Handle(SaveRequest(null, verifier), Student).Save);
        Assert.Equal(SaveResult.Invalid, h.Handle(SaveRequest(null), Elevated).Save);
        Assert.Empty(_saved);

        Assert.Equal(SaveResult.Saved, h.Handle(SaveRequest(null, verifier), Elevated).Save);
        Assert.Equal(verifier, Assert.Single(_saved).Verifier);

        // From now on the door is shut: the phrase is needed like everywhere else.
        Assert.Equal(SaveResult.Unauthorized, h.Handle(SaveRequest(null, PhraseVerifier.Create("втора фраза тук", 100_000)), Elevated).Save);
        Assert.Equal(UnlockResult.Accepted, h.Handle(new ServiceRequest(Commands.Unlock, "първа учителска фраза")).Unlock);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plaintext-in-the-file")]
    public void A_removed_or_damaged_verifier_after_a_phrase_was_set_is_tampering(string? stored)
    {
        var h = Saving(stored, phraseWasSet: true);
        var unlock = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките"));
        Assert.Equal(UnlockResult.Tampered, unlock.Unlock);
        Assert.Null(unlock.Token);

        // And it never reopens first-time setup, not even for an elevated caller.
        var save = h.Handle(SaveRequest(null, PhraseVerifier.Create("студентска фраза", 100_000)), Elevated);
        Assert.Equal(SaveResult.Unauthorized, save.Save);
        Assert.Empty(_saved);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"schemaVersion":99}""")]
    public void An_invalid_policy_is_refused_and_not_written(string json)
    {
        var h = Saving(Verifier, phraseWasSet: true);
        string token = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Token!;
        var r = h.Handle(SaveRequest(token, json: json));
        Assert.Equal(SaveResult.Invalid, r.Save);
        Assert.NotNull(r.Error);
        Assert.Empty(_saved);
    }

    [Fact]
    public void A_malformed_new_verifier_is_refused()
    {
        var h = Saving(Verifier, phraseWasSet: true);
        string token = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Token!;
        Assert.Equal(SaveResult.Invalid, h.Handle(SaveRequest(token, verifier: "the phrase in plain text")).Save);
        Assert.Empty(_saved);
    }

    [Fact]
    public void A_failed_write_is_reported()
    {
        var h = new RequestHandler(() => SampleStatus, () => Verifier, new AttemptThrottle(), () => _now,
            save: (_, _) => throw new IOException("disk full"));
        string token = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Token!;
        var r = h.Handle(SaveRequest(token));
        Assert.Equal(SaveResult.Failed, r.Save);
        Assert.Equal("disk full", r.Error);
    }

    [Fact]
    public void A_save_request_survives_the_wire_format()
    {
        var h = Saving(Verifier, phraseWasSet: true);
        string token = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Token!;
        var reply = ServiceProtocol.Decode<ServiceResponse>(h.HandleLine(ServiceProtocol.Encode(SaveRequest(token)), Student))!;
        Assert.Equal(SaveResult.Saved, reply.Save);
    }

    [Fact]
    public void Status_carries_blocked_attempts_after_the_cursor()
    {
        var feed = new AttemptFeed();
        var h = new RequestHandler(() => SampleStatus, () => Verifier, new AttemptThrottle(), () => _now, feed);
        feed.Record(new BlockedSite("chatgpt.com", true), _now);

        // A new tray gets the cursor but not the old attempt.
        var first = h.Handle(new ServiceRequest(Commands.Status));
        Assert.Equal(1, first.Cursor);
        Assert.Empty(first.Attempts!);

        feed.Record(new BlockedSite("poki.com", false), _now);
        var next = ServiceProtocol.Decode<ServiceResponse>(h.HandleLine("""{"command":"status","after":1}"""))!;
        Assert.Equal(2, next.Cursor);
        var attempt = Assert.Single(next.Attempts!);
        Assert.Equal("poki.com", attempt.Domain);
        Assert.False(attempt.IsAi);

        Assert.Empty(h.Handle(new ServiceRequest(Commands.Status, After: 2)).Attempts!);
    }

    [Fact]
    public void Allow_uninstall_needs_a_valid_unlock_token()
    {
        int authorised = 0;
        var h = new RequestHandler(() => SampleStatus, () => Verifier, new AttemptThrottle(), () => _now,
            allowUninstall: () => authorised++);

        // No token: refused, nothing authorised (a student has no phrase, so no token).
        var denied = h.Handle(new ServiceRequest(Commands.AllowUninstall));
        Assert.False(denied.Ok);
        Assert.Equal(0, authorised);

        // Unlock with the phrase, then authorise with the token it returns.
        string token = h.Handle(new ServiceRequest(Commands.Unlock, "отвори настройките")).Token!;
        var ok = h.Handle(new ServiceRequest(Commands.AllowUninstall, Token: token));
        Assert.True(ok.Ok);
        Assert.Equal(1, authorised);

        // A made-up token is refused.
        Assert.False(h.Handle(new ServiceRequest(Commands.AllowUninstall, Token: "deadbeef")).Ok);
        Assert.Equal(1, authorised);
    }
}
