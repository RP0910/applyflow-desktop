using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace ApplyFlow.Desktop.Host;

internal sealed class AnthropicProxy(CoreWebView2 core, string origin, Func<byte[], byte[]>? rewrite = null)
{
    private const string Api = "https://api.anthropic.com/*";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        UseCookies = false,
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase) { "Host", "Connection", "Content-Length", "Accept-Encoding", "Cookie" };

    private static readonly HashSet<string> NotReturned = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade", "Trailer", "Content-Length", "Content-Encoding", "Set-Cookie",
    };

    public void Attach()
    {
        core.AddWebResourceRequestedFilter(Api, CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnRequest;
    }

    private async void OnRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            e.Response = e.Request.Method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase)
                ? core.Environment.CreateWebResourceResponse(null, 204, "No Content", CorsHeaders())
                : await ForwardAsync(e.Request);
        }
        catch (Exception ex)
        {
            var body = JsonUtil.Stringify(new { type = "error", error = new { type = "api_error", message = $"Could not reach the Claude API: {ex.Message}" } });
            e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(body)), 502, "Bad Gateway", CorsHeaders() + "\nContent-Type: application/json");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task<CoreWebView2WebResourceResponse> ForwardAsync(CoreWebView2WebResourceRequest request)
    {
        using var outgoing = new HttpRequestMessage(new HttpMethod(request.Method), request.Uri);
        if (request.Content != null)
        {
            var body = new MemoryStream();
            request.Content.CopyTo(body);
            var bytes = body.ToArray();
            if (rewrite != null && request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
                bytes = rewrite(bytes);
            outgoing.Content = new ByteArrayContent(bytes);
        }
        foreach (var (name, value) in request.Headers)
        {
            if (NotForwarded.Contains(name)) continue;
            if (!outgoing.Headers.TryAddWithoutValidation(name, value)) outgoing.Content?.Headers.TryAddWithoutValidation(name, value);
        }
        using var response = await Http.SendAsync(outgoing);
        var headers = new StringBuilder(CorsHeaders());
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            if (!NotReturned.Contains(name) && !name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase)) headers.Append("\n").Append(name).Append(": ").AppendJoin(", ", values);
        return core.Environment.CreateWebResourceResponse(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), (int)response.StatusCode, response.ReasonPhrase ?? "", headers.ToString());
    }

    private string CorsHeaders() =>
        $"Access-Control-Allow-Origin: {origin}\n"
        + "Access-Control-Allow-Headers: *, authorization, content-type, anthropic-version, x-api-key, anthropic-dangerous-direct-browser-access\n"
        + "Access-Control-Allow-Methods: GET, POST, OPTIONS\n"
        + "Access-Control-Expose-Headers: request-id, retry-after, anthropic-ratelimit-requests-remaining";
}
