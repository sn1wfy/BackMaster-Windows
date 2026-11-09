using BackMaster.Core.Policy;

namespace BackMaster.Core.Filtering;

/// <summary>
/// Decides whether a running program should be terminated, from the administrator's list of
/// blocked process names. Names are matched without their ".exe" and without a path, case is
/// ignored, and a "*" in a pattern matches any run of characters. A short list of critical
/// Windows processes (and BackMaster itself) is never matched, so a careless "*" or a name
/// like "explorer" cannot take down the session.
/// </summary>
public sealed class ProcessBlockList
{
    // Killing any of these would log the student out or break the desktop, so no policy may.
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "memorycompression", "smss", "csrss", "wininit", "winlogon",
        "services", "lsass", "svchost", "dwm", "explorer", "fontdrvhost", "sihost", "taskhostw",
        "ctfmon", "runtimebroker", "dllhost", "conhost", "spoolsv", "searchhost", "searchindexer",
        "startmenuexperiencehost", "shellexperiencehost", "textinputhost", "applicationframehost",
        "lockapp", "logonui", "userinit", "winlogonexe", "backmaster", "backmaster.service",
        "backmaster.tray", "msmpeng", "nissrv", "securityhealthservice", "securityhealthsystray",
    };

    private readonly HashSet<string> _exact = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _wild = new();

    public static ProcessBlockList Empty { get; } = new(Array.Empty<string>());

    public ProcessBlockList(IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        foreach (string raw in patterns)
        {
            string p = Normalize(raw);
            if (p.Length == 0 || p == "*") continue;   // empty or match-everything: ignored on purpose
            if (p.Contains('*')) _wild.Add(p);
            else _exact.Add(p);
        }
    }

    public static ProcessBlockList From(ClassroomPolicy policy) => new(policy.Apps.BlockedProcesses);

    public int Count => _exact.Count + _wild.Count;

    /// <summary>Trims, lower-cases and drops a trailing ".exe", so "Steam.exe" and "steam" are one.</summary>
    public static string Normalize(string name)
    {
        string n = (name ?? "").Trim().ToLowerInvariant();
        if (n.EndsWith(".exe", StringComparison.Ordinal)) n = n[..^4];
        return n;
    }

    /// <summary>True if a process with this image name should be terminated.</summary>
    public bool Blocks(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string n = Normalize(processName);
        if (n.Length == 0 || Protected.Contains(n)) return false;
        if (_exact.Contains(n)) return true;
        foreach (string pattern in _wild)
            if (GlobMatch(n, pattern)) return true;
        return false;
    }

    /// <summary>Case-insensitive glob where "*" matches any run of characters (text is already lower-cased).</summary>
    private static bool GlobMatch(string text, string pattern)
    {
        int t = 0, p = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = t;
            }
            else if (p < pattern.Length && pattern[p] == text[t])
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++mark;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
