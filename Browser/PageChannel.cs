using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Browser;

/// <summary>
/// Runs ApplyFlow's page script in an isolated world of the jobs page and carries its messages. This is what Electron's
/// preload script with contextIsolation did: the script starts with each new document, reads and fills the same page, and
/// the site's own scripts can neither see it nor use its connection to the app.
/// </summary>
internal sealed class PageChannel(string hostScript, string pageScript)
{
    private const string World = "applyflow";
    private ICdp? _cdp;
    private int _context;
    /// <summary>Counts documents, so work for the page before is dropped.</summary>
    private int _document;

    /// <summary>A new document replaced the page. Nothing can be sent until it reports AF_READY.</summary>
    public event Action<string>? Navigated;
    public event Action<string, JsonObject>? Message;
    /// <summary>The page asks the app to do something (channel, request) and waits for the result.</summary>
    public Func<string, JsonObject, Task<object?>>? Request { get; set; }

    public async Task StartAsync(ICdp cdp)
    {
        _cdp = cdp;
        cdp.On("Page.frameNavigated", e =>
        {
            if (e["frame"] is JsonObject frame && frame["parentId"] is null) _ = OpenAsync(frame["id"].AsString() ?? "", frame["url"].AsString() ?? "");
        });
        await cdp.Send("Page.enable");
    }

    public Task Deliver(string channel, JsonObject payload) =>
        _context == 0
            ? throw new InvalidOperationException("Could not establish connection. Receiving end does not exist.")
            : _cdp!.Evaluate($"globalThis.__afDeliver({JsonUtil.Stringify(channel)}, {payload.ToJson()}); true", _context);

    private async Task OpenAsync(string frameId, string url)
    {
        var document = ++_document;
        _context = 0;
        Navigated?.Invoke(url);
        try
        {
            var world = await _cdp!.Send("Page.createIsolatedWorld", new JsonObject { ["frameId"] = frameId, ["worldName"] = World });
            if (document != _document) return;
            var context = world["executionContextId"].AsInt();
            _context = context;
            var started = await _cdp.Evaluate($"(() => {{ if (globalThis.__afHost) return false;\n{hostScript}\n{pageScript}\nreturn true; }})()", context);
            if (document != _document) return;
            // Back or Forward can bring back a page whose script is still running. It will not announce itself again.
            if (started.AsBool() == false) Message?.Invoke("af:event", new JsonObject { ["type"] = "AF_READY" });
            await PumpAsync(document, context);
        }
        catch (Exception)
        {
            // The document was replaced, or it is a page scripts cannot run in. The next navigation starts again.
        }
    }

    private async Task PumpAsync(int document, int context)
    {
        while (document == _document)
        {
            var batch = JsonUtil.ParseNode((await _cdp!.Evaluate("globalThis.__afPump()", context)).AsString()) as JsonArray;
            if (document != _document) return;
            foreach (var message in batch?.OfType<JsonObject>() ?? [])
            {
                var channel = message["channel"].AsString() ?? "";
                if (message["kind"].AsString() == "send") Message?.Invoke(channel, message["payload"] as JsonObject ?? new JsonObject());
                else if (message["kind"].AsString() == "invoke") _ = AnswerAsync(message["id"].AsInt(), channel, message["req"] as JsonObject ?? new JsonObject(), context);
            }
        }
    }

    private async Task AnswerAsync(int id, string channel, JsonObject request, int context)
    {
        string body;
        try
        {
            var result = Request is null ? null : await Request(channel, request);
            body = JsonUtil.Stringify(new { result });
        }
        catch (Exception e)
        {
            body = JsonUtil.Stringify(new { error = e.Message });
        }
        try { await _cdp!.Evaluate($"globalThis.__afReply({id}, {body}); true", context); }
        catch (Exception) { /* the page that asked is gone */ }
    }
}
