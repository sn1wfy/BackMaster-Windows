using System.Globalization;
using System.Text.RegularExpressions;

namespace BackMaster.Core.Filtering;

public static partial class DomainName
{
    private static readonly IdnMapping Idn = new();

    /// <summary>
    /// Turns what a teacher types ("https://www.ChatGPT.com/c/123", "Пример.бг") into a
    /// lowercase ASCII host name ("chatgpt.com", "xn--e1afmkfd.xn--90ae"), or null if it
    /// is not a usable domain. A leading "www." is dropped because both forms are blocked.
    /// </summary>
    public static string? Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string s = input.Trim();

        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        int cut = s.IndexOfAny(new[] { '/', '?', '#' });
        if (cut >= 0) s = s[..cut];
        int at = s.LastIndexOf('@');
        if (at >= 0) s = s[(at + 1)..];
        int colon = s.IndexOf(':');
        if (colon >= 0) s = s[..colon];
        s = s.TrimEnd('.');
        if (s.StartsWith("*.", StringComparison.Ordinal)) s = s[2..];

        try
        {
            s = Idn.GetAscii(s).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (s.StartsWith("www.", StringComparison.Ordinal) && s.Count(c => c == '.') >= 2) s = s[4..];
        return s.Length <= 253 && HostRegex().IsMatch(s) ? s : null;
    }

    /// <summary>
    /// Turns a suffix rule a teacher types ("*.ai", ".ai", "*.example.com") into a leading-dot
    /// ASCII suffix (".ai", ".example.com"), or null if it is not a usable suffix. A rule
    /// matches a host that is, or ends in a label boundary before, the suffix: ".ai" blocks
    /// "chatgpt.ai" and "a.b.ai" but not "notai.com". A bare domain without the leading dot or
    /// "*." (e.g. "chatgpt.com") is NOT a suffix rule and returns null — list those as exact
    /// domains instead.
    /// </summary>
    public static string? NormalizeSuffix(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string s = input.Trim();
        if (s.StartsWith("*.", StringComparison.Ordinal)) s = s[1..]; // "*.ai" -> ".ai"
        if (!s.StartsWith('.')) return null;                          // must be written as a suffix
        string body = s[1..].TrimEnd('.');
        if (body.Length == 0) return null;
        try
        {
            body = Idn.GetAscii(body).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
        return body.Length <= 253 && SuffixBodyRegex().IsMatch(body) ? "." + body : null;
    }

    /// <summary>True when <paramref name="host"/> falls under the leading-dot <paramref name="suffix"/>.</summary>
    public static bool MatchesSuffix(string host, string suffix) =>
        host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.Ordinal);

    // At least two labels, the last one alphabetic (or punycode), so IP addresses are rejected.
    [GeneratedRegex(@"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?:[a-z]{2,63}|xn--[a-z0-9-]{1,59})$")]
    private static partial Regex HostRegex();

    // One or more labels, so a bare TLD suffix body like "ai" and a multi-label "example.com"
    // are both accepted. IP-like all-numeric bodies are still rejected by the last-label rule.
    [GeneratedRegex(@"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)*(?:[a-z]{2,63}|xn--[a-z0-9-]{1,59})$")]
    private static partial Regex SuffixBodyRegex();
}
