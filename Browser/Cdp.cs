using System.Text.Json.Nodes;

namespace ApplyFlow.Desktop.Browser;

internal interface ICdp
{
    Task<JsonObject> Send(string method, JsonObject? args = null);
    void On(string eventName, Action<JsonObject> handler);
}

internal sealed class PageScriptException(string message) : Exception(message);

internal static class CdpExtensions
{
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
