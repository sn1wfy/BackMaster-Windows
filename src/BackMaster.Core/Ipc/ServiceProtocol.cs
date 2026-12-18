using System.Text.Json;
using System.Text.Json.Serialization;
using BackMaster.Core.Filtering;
using BackMaster.Core.Scheduling;

namespace BackMaster.Core.Ipc;

/// <summary>
/// The tray talks to the service over a local named pipe, one JSON object per line in
/// each direction. The service never trusts the tray: it answers questions, checks
/// phrases, and saves settings only for a caller holding a token it handed out for the
/// correct phrase. The service is the only writer of the settings; Windows administrator
/// rights alone are not enough, because on classroom PCs the students have them too.
/// </summary>
public static class ServiceProtocol
{
    public const string PipeName = "BackMaster.Service";

    /// <summary>Longest request line the server reads; anything longer is dropped. Large
    /// enough for a save carrying a policy with long domain and program lists.</summary>
    public const int MaxRequestChars = 128 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Encode<T>(T message) => JsonSerializer.Serialize(message, JsonOptions);

    public static T? Decode<T>(string line) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(line, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public static class Commands
{
    public const string Status = "status";
    public const string Unlock = "unlock";
    public const string Save = "save";

    /// <summary>Authorise a one-time uninstall; needs a token from an accepted unlock.</summary>
    public const string AllowUninstall = "allow-uninstall";
}

/// <param name="After">For status: also return blocked attempts newer than this cursor.</param>
/// <param name="Token">For save: the token an accepted unlock returned.</param>
/// <param name="PolicyJson">For save: the complete policy.json to write.</param>
/// <param name="Verifier">For save: a new phrase verifier (never the phrase), or null to keep the phrase.</param>
public sealed record ServiceRequest(
    string Command,
    string? Phrase = null,
    long? After = null,
    string? Token = null,
    string? PolicyJson = null,
    string? Verifier = null);

public enum UnlockResult
{
    Accepted,
    Rejected,
    /// <summary>Too many wrong guesses; see <see cref="ServiceResponse.RetryAfterSeconds"/>.</summary>
    LockedOut,
    /// <summary>No phrase has been set yet; an administrator must set one first.</summary>
    NotConfigured,
    /// <summary>
    /// A phrase was set on this PC, but its verifier is now missing or damaged. Treated as
    /// tampering, not as a first run: nothing unlocks until the phrase is reset deliberately
    /// (scripts\Remove-BackMaster.ps1 -ResetPhrase, or uninstall and reinstall).
    /// </summary>
    Tampered,
}

public enum SaveResult
{
    Saved,
    /// <summary>No valid token, and this is not an elevated first-time setup.</summary>
    Unauthorized,
    /// <summary>The policy or verifier was rejected; <see cref="ServiceResponse.Error"/> says why.</summary>
    Invalid,
    /// <summary>The files could not be written; <see cref="ServiceResponse.Error"/> says why.</summary>
    Failed,
}

/// <summary>Who is on the other end of the pipe, as far as the service could tell.</summary>
/// <param name="IsElevated">The calling process runs with administrator rights (elevated).</param>
public sealed record PipeCaller(bool IsElevated)
{
    /// <summary>Unidentified callers are treated as not elevated.</summary>
    public static PipeCaller Unknown { get; } = new(false);
}

public sealed record ServiceResponse(
    bool Ok,
    string? Error = null,
    ServiceStatus? Status = null,
    UnlockResult? Unlock = null,
    int? RetryAfterSeconds = null,
    IReadOnlyList<BlockedAttempt>? Attempts = null,
    long? Cursor = null,
    string? Token = null,
    SaveResult? Save = null);

/// <param name="PolicyError">Set when policy.json could not be read; the service keeps the last good policy.</param>
public sealed record ServiceStatus(
    bool Enforce,
    EnforcementMode Mode,
    DateTimeOffset? NextChangeUtc,
    string TimeZone,
    int BlockedDomainCount,
    string Reason,
    string? PolicyError = null);
