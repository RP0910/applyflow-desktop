using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Claude;

namespace ApplyFlow.Desktop.DeepSeek;

internal static class DeepSeekSite
{
    public const string Host = "chat.deepseek.com";
    public const string Home = "https://chat.deepseek.com/";
    public const string Login = "https://chat.deepseek.com/sign_in";
    public static readonly string[] WorkerSites = ["deepseek.com", "google.com", "gstatic.com", "microsoftonline.com", "live.com", "apple.com"];
    public static readonly string[] ResetSites = ["chat.deepseek.com", "deepseek.com", "www.deepseek.com", "accounts.google.com"];

    public static bool IsDeepSeekUrl(string url) =>
        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Navigation.IsOnSite(url, "deepseek.com");

    public static bool SamePath(string a, string b) => ClaudeSite.SamePath(a, b);

    public static bool WorkerAllowed(string url)
    {
        if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https") return false;
        if (u.Host == "challenges.cloudflare.com") return true;
        return WorkerSites.Any(site => Navigation.IsHost(u.Host, site));
    }

    public static bool OnSignInPage(string href) =>
        Uri.TryCreate(href, UriKind.Absolute, out var u)
        && (u.AbsolutePath.Contains("/sign_in", StringComparison.OrdinalIgnoreCase)
            || u.AbsolutePath.Contains("/sign_up", StringComparison.OrdinalIgnoreCase)
            || Navigation.IsSignInHost(u.Host));
}
