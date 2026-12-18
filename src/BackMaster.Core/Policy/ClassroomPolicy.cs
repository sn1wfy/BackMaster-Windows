using BackMaster.Core.Scheduling;

namespace BackMaster.Core.Policy;

/// <summary>
/// The administrator's settings, stored as %ProgramData%\BackMaster\policy.json.
/// Readable by every user (the tray needs the hotkey), writable by Administrators only.
/// The unlock phrase verifier is deliberately not part of it; see <see cref="Security.PhraseVerifier"/>.
/// </summary>
public sealed record ClassroomPolicy(
    int SchemaVersion,
    ScheduleSection Schedule,
    FilteringSection Filtering,
    AccessSection Access,
    AppSection Apps,
    ReportingSection? Reporting = null)
{
    public const int CurrentSchemaVersion = 1;

    public static ClassroomPolicy Default { get; } = new(
        CurrentSchemaVersion,
        new ScheduleSection(
            EnforcementMode.Scheduled,
            ClassSchedule.DefaultTimeZoneId,
            ClassSchedule.DefaultWindows.Select(PeriodSpec.From).ToList()),
        FilteringSection.Default,
        AccessSection.Default,
        AppSection.Default,
        ReportingSection.Default);
}

/// <summary>
/// Check-in. When enabled the service POSTs this PC's name and enforcement status to
/// <paramref name="Url"/> every <paramref name="IntervalSeconds"/>, so a PC where BackMaster
/// has been stopped or removed stops reporting and shows as missing on the teacher's list.
/// Only the machine name and status are sent, never anything about who is signed in.
/// </summary>
/// <param name="Url">Where to POST, e.g. "http://192.168.1.10:8080/checkin". Empty = off.</param>
/// <param name="IntervalSeconds">Seconds between check-ins; clamped to 15..3600.</param>
public sealed record ReportingSection(bool Enabled, string Url, int IntervalSeconds)
{
    public static ReportingSection Default { get; } = new(false, "", 60);

    public int EffectiveInterval => Math.Clamp(IntervalSeconds, 15, 3600);
}

public sealed record ScheduleSection(EnforcementMode Mode, string TimeZone, IReadOnlyList<PeriodSpec> Periods);

/// <param name="Start">Wall-clock "HH:mm" in the schedule's time zone.</param>
public sealed record PeriodSpec(DayOfWeek Day, string Start, string End)
{
    public static PeriodSpec From(ClassWindow w) => new(w.Day, w.Start.ToString("HH\\:mm"), w.End.ToString("HH\\:mm"));
}

/// <param name="AiDomains">AI assistants; the fox explains these with the ai_blocked message.</param>
/// <param name="BlockedDomains">Any other site closed during lessons (games, video, ...).</param>
public sealed record FilteringSection(IReadOnlyList<string> AiDomains, IReadOnlyList<string> BlockedDomains)
{
    public static FilteringSection Default { get; } = new(
        new[]
        {
            "*.ai",
            "chatgpt.com", "chat.openai.com", "openai.com", "oaistatic.com", "oaiusercontent.com",
            "gemini.google.com", "bard.google.com", "aistudio.google.com",
            "claude.ai", "anthropic.com",
            "copilot.microsoft.com", "copilot.cloud.microsoft",
            "perplexity.ai", "poe.com", "deepseek.com", "chat.deepseek.com",
            "character.ai", "you.com", "phind.com", "chat.mistral.ai", "grok.com", "x.ai",
            "blackbox.ai", "codeium.com", "tabnine.com", "quillbot.com",
        },
        new[]
        {
            "poki.com", "crazygames.com", "y8.com", "friv.com", "miniclip.com", "coolmathgames.com",
            "roblox.com", "slither.io", "agar.io", "krunker.io",
        });
}

/// <param name="Hotkey">Global shortcut that opens the phrase dialog, e.g. "Ctrl+Alt+Shift+B".</param>
public sealed record AccessSection(string Hotkey)
{
    public static AccessSection Default { get; } = new("Ctrl+Alt+Shift+B");
}

/// <summary>
/// Programs the service terminates on sight. Unlike the website block, this is not tied to
/// the timetable: a listed program is closed whenever enforcement is not turned off
/// (AlwaysOff), because games have no place on a school PC at any hour.
/// </summary>
/// <param name="BlockedProcesses">
/// Process image names, without the ".exe" and without a path; matching ignores case, and a
/// "*" is a wildcard (e.g. "Badlion*", "*BeachBuggy*"). A lone "*" is ignored, and a short
/// list of critical Windows processes is never killed, so a careless entry cannot brick the
/// session.
/// </param>
public sealed record AppSection(IReadOnlyList<string> BlockedProcesses)
{
    public static AppSection Default { get; } = new(new[]
    {
        // Game stores and launchers.
        "steam", "steamwebhelper", "EpicGamesLauncher", "EpicWebHelper",
        // Minecraft: Java and Bedrock (Store), plus the launchers students install themselves.
        "Minecraft", "MinecraftLauncher", "Minecraft.Windows", "MinecraftOEMLauncher",
        "TLauncher", "lunarclient", "PrismLauncher", "MultiMC", "ATLauncher", "HMCL",
        "GDLauncher", "CurseForge", "Modrinth", "SKLauncher", "Technic", "Badlion*", "Feather*",
        // Roblox.
        "RobloxPlayerBeta", "RobloxPlayerLauncher",
        // Beach Buggy Racing (Microsoft Store). Confirm the exact process name on the PC.
        "*BeachBuggy*",
    });
}
