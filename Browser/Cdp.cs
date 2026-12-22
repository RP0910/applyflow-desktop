using System.Text.Json.Nodes;

namespace ApplyFlow.Desktop.Browser;

/// <summary>A DevTools-protocol connection to one page: the jobs WebView2, or a tab of the separate Chrome.</summary>
internal interface ICdp
{
    Task<JsonObject> Send(string method, JsonObject? args = null);
    void On(string eventName, Action<JsonObject> handler);
}

/// <summary>The page ran the script and the script threw. Any other failure means the page did not run it.</summary>
internal sealed class PageScriptException(string message) : Exception(message);

internal static class CdpExtensions
{
    /// <summary>
    /// Runs a script and waits for its promise. ExecuteScriptAsync does not: for an async script it returns "{}" at once.
    /// Without a context the script runs in the page's own world.
    /// </summary>
    public static async Task<JsonNode?> Evaluate(this ICdp cdp, string expression, int? contextId = null, bool userGesture = false)
    {
        var args = new JsonObject { ["expression"] = expression, ["returnByValue"] = true, ["awaitPromise"] = true, ["userGesture"] = userGesture };
        if (contextId != null) args["contextId"] = contextId;
        var reply = await cdp.Send("Runtime.evaluate", args);
        if (reply["exceptionDetails"] is JsonObject failed)
            throw new PageScriptException(failed["exception"]?["description"]?.ToString() ?? failed["text"]?.ToString() ?? "The page script failed.");
        return reply["result"]?["value"]?.DeepClone();
    }
}
