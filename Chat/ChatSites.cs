using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Claude;

namespace ApplyFlow.Desktop.Chat;

internal sealed record ChatSite(
    string Id,
    string Label,
    string Host,
    string Home,
    string Login,
    string Model,
    string PageGlobal,
    string[] WorkerSites,
    string[] ResetSites,
    bool AllowAnonymous,
    string[]? SiteHosts = null,
    string[]? SignInHosts = null)
{
    public bool IsSiteUrl(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var host in SiteHosts ?? [Host])
            if (Navigation.IsOnSite(url, host)) return true;
        return false;
    }

    public bool SamePath(string a, string b) => ClaudeSite.SamePath(a, b);

    public bool WorkerAllowed(string url)
    {
        if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https") return false;
        if (u.Host == "challenges.cloudflare.com") return true;
        return WorkerSites.Any(site => Navigation.IsHost(u.Host, site));
    }

    public bool OnSignInPage(string href) =>
        Uri.TryCreate(href, UriKind.Absolute, out var u)
        && (Navigation.IsSignInHost(u.Host)
            || (SignInHosts ?? []).Any(host => Navigation.IsHost(u.Host, host))
            || u.AbsolutePath.Contains("/signin", StringComparison.OrdinalIgnoreCase)
            || u.AbsolutePath.Contains("/sign_in", StringComparison.OrdinalIgnoreCase)
            || u.AbsolutePath.Contains("/login", StringComparison.OrdinalIgnoreCase)
            || u.AbsolutePath.Contains("/auth", StringComparison.OrdinalIgnoreCase)
            || u.AbsolutePath.Contains("/ServiceLogin", StringComparison.OrdinalIgnoreCase));
}

internal static class ChatSites
{
    public static readonly ChatSite Duck = new(
        "duck",
        "Duck.ai",
        "duck.ai",
        "https://duck.ai/",
        "https://duck.ai/",
        "duck.ai",
        "__afDuck",
        ["duck.ai", "duckduckgo.com", "google.com", "gstatic.com"],
        ["duck.ai", "www.duck.ai", "duckduckgo.com", "www.duckduckgo.com"],
        AllowAnonymous: true,
        SiteHosts: ["duck.ai", "duckduckgo.com"]);

    public static readonly ChatSite Gemini = new(
        "gemini",
        "Gemini",
        "gemini.google.com",
        "https://gemini.google.com/app",
        "https://gemini.google.com/app",
        "gemini",
        "__afGemini",
        ["gemini.google.com", "google.com", "gstatic.com", "googleusercontent.com", "youtube.com"],
        ["gemini.google.com", "accounts.google.com", "google.com"],
        AllowAnonymous: false);

    public static readonly ChatSite ChatGpt = new(
        "chatgpt",
        "ChatGPT",
        "chatgpt.com",
        "https://chatgpt.com/",
        "https://chatgpt.com/auth/login",
        "chatgpt",
        "__afChatGpt",
        ["chatgpt.com", "openai.com", "chat.openai.com", "auth.openai.com", "oaistatic.com", "oaiusercontent.com", "google.com", "gstatic.com", "microsoftonline.com", "live.com", "apple.com", "cloudflare.com"],
        ["chatgpt.com", "www.chatgpt.com", "chat.openai.com", "openai.com", "auth.openai.com", "accounts.google.com"],
        AllowAnonymous: false,
        SiteHosts: ["chatgpt.com", "openai.com", "chat.openai.com"],
        SignInHosts: ["auth.openai.com", "auth0.openai.com", "accounts.google.com"]);
}
