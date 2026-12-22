using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;
using Microsoft.Web.WebView2.Core;

namespace ApplyFlow.Desktop.Browser;

/// <summary>DevTools protocol of a WebView2. Use it on the window's thread only, like the WebView2 itself.</summary>
internal sealed class WebViewCdp(CoreWebView2 core) : ICdp
{
    public async Task<JsonObject> Send(string method, JsonObject? args = null) =>
        JsonUtil.ParseNode(await core.CallDevToolsProtocolMethodAsync(method, args is null ? "{}" : args.ToJson())) as JsonObject ?? new JsonObject();

    public void On(string eventName, Action<JsonObject> handler) =>
        core.GetDevToolsProtocolEventReceiver(eventName).DevToolsProtocolEventReceived += (_, e) =>
        {
            if (JsonUtil.ParseNode(e.ParameterObjectAsJson) is JsonObject args) handler(args);
        };
}
