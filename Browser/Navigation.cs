using System.Text.RegularExpressions;

namespace ApplyFlow.Desktop.Browser;

/// <summary>Address rules, ported from browserPolicy.ts and src/services/platforms/dice/navigation.ts.</summary>
internal static class Navigation
{
    private const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>True for the site itself and its subdomains, not for a name that only ends the same way (evil-dice.com).</summary>
    public static bool IsHost(string host, string site) =>
        host.Equals(site, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase);

    public static bool IsOnSite(string url, string site) => Uri.TryCreate(url, UriKind.Absolute, out var u) && IsHost(u.Host, site);

    public static bool IsWeb(string? url) => Regex.IsMatch(url ?? "", @"^https?://", Flags);

    public static bool IsBlank(string? url) => string.IsNullOrEmpty(url) || url.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase);

    public static bool IsNavigable(string url)
    {
        if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.Host.Length > 0;
    }

    public static bool IsDiceSearchUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var path = u.AbsolutePath.TrimEnd('/');
        if (IsHost(u.Host, "jobright.ai"))
            return Regex.IsMatch(path, @"^/jobs(/(?!info/)[^/]+)?$", Flags) && string.IsNullOrEmpty(QueryValue(u.Query, "jobId"));
        if (!IsHost(u.Host, "dice.com")) return false;
        if (Regex.IsMatch(path, @"^/jobs/(detail|job-detail)\b", Flags)) return false;
        return Regex.IsMatch(path, @"^/jobs$", Flags) || Regex.IsMatch(path, @"^/jobs/q-[^/]+", Flags);
    }

    public static bool IsDiceApplicationUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (IsHost(u.Host, "dice.com")) return u.AbsolutePath.StartsWith("/job-applications/", StringComparison.OrdinalIgnoreCase);
        return IsHost(u.Host, "greenhouse.io") || IsHost(u.Host, "lever.co") || IsHost(u.Host, "ashbyhq.com");
    }

    public static int BackTargetIndex(IReadOnlyList<string> urls, int active)
    {
        if (active <= 0 || active >= urls.Count) return -1;
        if (!IsDiceApplicationUrl(urls[active])) return active - 1;
        var i = active;
        while (i >= 0 && IsDiceApplicationUrl(urls[i])) i--;
        return i;
    }

    public static int SearchIndex(IReadOnlyList<string> urls, int active)
    {
        for (var i = Math.Min(active - 1, urls.Count - 1); i >= 0; i--)
            if (IsDiceSearchUrl(urls[i])) return i;
        return -1;
    }

    public static bool IsChallengeTitle(string? title) => (title ?? "").Trim().StartsWith("just a moment", StringComparison.OrdinalIgnoreCase);

    public static bool IsSignInUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        return IsSignInHost(u.Host) || Regex.IsMatch(u.AbsolutePath, @"/(login|signin|sign-in|sign_in|logout|oauth2?|sso|saml|magic-link|authorize)(/|$)", Flags);
    }

    public static bool IsSignInHost(string host) =>
        IsHost(host, "accounts.google.com") || IsHost(host, "login.microsoftonline.com") || IsHost(host, "login.live.com") || IsHost(host, "appleid.apple.com");

    public static bool IsOauthHost(string? url) =>
        Regex.IsMatch(url ?? "", @"accounts\.google\.com|appleid\.apple\.com|linkedin\.com/oauth|login\.microsoftonline\.com|facebook\.com/(v\d|dialog)", Flags);

    public static bool IsJobBoard(string? url) => Regex.IsMatch(url ?? "", @"^https://([^/]+\.)?(jobright\.ai|dice\.com)/", Flags);

    public static string? NormalizeAddress(string input)
    {
        var v = input.Trim();
        if (v.Length == 0) return null;
        if (IsWeb(v) || v.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return IsNavigable(v) ? v : null;
        var looksLikeSite = !v.Any(char.IsWhiteSpace)
                            && (Regex.IsMatch(v, @"^localhost(:[0-9]+)?(/|$)", Flags) || Regex.IsMatch(v, @"^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)+(:[0-9]+)?(/.*)?$"));
        if (looksLikeSite) return IsNavigable("https://" + v) ? "https://" + v : null;
        return "https://www.google.com/search?q=" + EncodeComponent(v);
    }

    /// <summary>What was typed into the Jobs tab: a link, a site, or words to search for on Dice.</summary>
    public static string NormalizeJobs(string url)
    {
        if (IsWeb(url)) return url;
        return Regex.IsMatch(url, @"\.[A-Za-z0-9_]{2,}(/|$)") ? "https://" + url : "https://www.dice.com/jobs?q=" + EncodeComponent(url);
    }

    /// <summary>Drops the query and fragment, which can hold tokens and personal data, before an address is logged.</summary>
    public static string RedactUrl(string url)
    {
        if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return url[..Math.Min(40, url.Length)];
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return "(not a URL)";
        if (u.Scheme is not ("https" or "http")) return $"{u.Scheme}:…";
        var path = u.AbsolutePath.Length > 80 ? u.AbsolutePath[..80] + "…" : u.AbsolutePath;
        return u.GetLeftPart(UriPartial.Authority) + path;
    }

    /// <summary>Like encodeURIComponent, which leaves ! ' ( ) * as they are.</summary>
    private static string EncodeComponent(string text) => Regex.Replace(Uri.EscapeDataString(text), "%2[1789A]", m => Uri.UnescapeDataString(m.Value));

    private static string? QueryValue(string query, string key)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (Uri.UnescapeDataString(pair[0]) == key) return pair.Length < 2 ? "" : Uri.UnescapeDataString(pair[1]);
        }
        return null;
    }
}
