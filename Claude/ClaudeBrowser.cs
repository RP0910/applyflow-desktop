using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Browser;

namespace ApplyFlow.Desktop.Claude;

/// <summary>One Claude.ai page. Ported from electron/claude/claudeBrowser.ts. Window thread only.</summary>
internal interface IClaudeTab
{
    int Id { get; }
    string Url { get; }
    bool IsClosed { get; }
    bool OnChallengePage { get; }
    Task LoadAsync(string url, int timeoutMs);
    /// <summary>Drops the page's "leave site?" handler so the next chat can open.</summary>
    Task PrepareForNavigationAsync();
    Task<JsonNode?> RunAsync(string code, bool userGesture = false);
    void Focus();
    void Close();
    /// <summary>Runs at once when the tab is already closed.</summary>
    void OnClosed(Action callback);
}

/// <summary>The answer of a site to a page load (not to its images or scripts).</summary>
internal sealed record ClaudeResponse(int TabId, string Url, int Status, bool Challenge);

/// <summary>Where Claude.ai runs: a separate Google Chrome, or WebView2 when Chrome is not installed.</summary>
internal interface IClaudeBrowser
{
    string Partition { get; }
    bool IsAlive { get; }
    event Action<ClaudeResponse>? MainResponse;
    /// <summary>The hidden tab that writes the chats.</summary>
    Task<IClaudeTab> OpenWorkerAsync();
    Task<IClaudeTab> OpenLoginAsync(string url);
    /// <summary>Signs out: deletes the cookies and site data of this browser only.</summary>
    Task ResetAsync();
    /// <summary>Storage facts for the diagnostics page, when this browser can tell them.</summary>
    Task<object?> ReportAsync();
    /// <summary>Ends when the browser is closed. Chrome gets a moment to save the session first.</summary>
    Task CloseAsync();
}

internal static class ClaudeSite
{
    public const string ReleaseUnload =
        "window.onbeforeunload=null;window.addEventListener(\"beforeunload\",function(e){e.stopImmediatePropagation();},true);true";

    public static bool IsClaudeUrl(string url) => url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Navigation.IsOnSite(url, "claude.ai");

    public static bool SamePath(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
        && x.GetLeftPart(UriPartial.Authority) == y.GetLeftPart(UriPartial.Authority)
        && x.AbsolutePath.TrimEnd('/') == y.AbsolutePath.TrimEnd('/');

    /// <summary>The hidden tab stays on Claude.ai and the sites its sign-in uses.</summary>
    public static bool WorkerAllowed(string url)
    {
        if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https") return false;
        string[] sites = ["claude.ai", "anthropic.com", "google.com", "gstatic.com", "microsoftonline.com", "live.com", "apple.com"];
        return u.Host == "challenges.cloudflare.com" || sites.Any(site => Navigation.IsHost(u.Host, site));
    }
}
