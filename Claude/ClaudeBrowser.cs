using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Browser;

namespace ApplyFlow.Desktop.Claude;

internal interface IClaudeTab
{
    int Id { get; }
    string Url { get; }
    bool IsClosed { get; }
    bool OnChallengePage { get; }
    Task LoadAsync(string url, int timeoutMs);
    Task PrepareForNavigationAsync();
    Task<JsonNode?> RunAsync(string code, bool userGesture = false);
    void Focus();
    void Close();
    void OnClosed(Action callback);
}

internal sealed record ClaudeResponse(int TabId, string Url, int Status, bool Challenge);

internal interface IClaudeBrowser
{
    string Partition { get; }
    bool IsAlive { get; }
    event Action<ClaudeResponse>? MainResponse;
    Task<IClaudeTab> OpenWorkerAsync();
    Task<IClaudeTab> OpenLoginAsync(string url);
    Task ResetAsync();
    Task<object?> ReportAsync();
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

    public static bool WorkerAllowed(string url)
    {
        if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https") return false;
        string[] sites = ["claude.ai", "anthropic.com", "google.com", "gstatic.com", "microsoftonline.com", "live.com", "apple.com"];
        return u.Host == "challenges.cloudflare.com" || sites.Any(site => Navigation.IsHost(u.Host, site));
    }
}
