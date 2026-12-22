using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Browser;

/// <summary>
/// Runs ApplyFlow's scripts next to a page instead of inside it: same document, separate variables. The world is made again
/// after every navigation. Needs Page.enable; Runtime.enable is not used.
/// </summary>
internal sealed class IsolatedWorld
{
    private readonly ICdp _cdp;
    private readonly string _name;
    private int _context;

    public IsolatedWorld(ICdp cdp, string name)
    {
        _cdp = cdp;
        _name = name;
        cdp.On("Page.frameNavigated", e =>
        {
            if (e["frame"] is not JsonObject frame || frame["parentId"] is not null) return;
            MainFrame = frame["id"].AsString() ?? "";
            _context = 0;
        });
    }

    public string MainFrame { get; private set; } = "";

    /// <summary>Reads the frame of a page that was already open. Returns its address.</summary>
    public async Task<string> ReadFrameAsync()
    {
        var tree = await _cdp.Send("Page.getFrameTree");
        MainFrame = tree["frameTree"]?["frame"]?["id"].AsString() ?? "";
        return tree["frameTree"]?["frame"]?["url"].AsString() ?? "";
    }

    public async Task<JsonNode?> RunAsync(string code, bool userGesture = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (_context == 0)
            {
                if (MainFrame.Length == 0) await ReadFrameAsync();
                var made = await _cdp.Send("Page.createIsolatedWorld", new JsonObject { ["frameId"] = MainFrame, ["worldName"] = _name });
                _context = made["executionContextId"].AsInt();
            }
            try
            {
                return await _cdp.Evaluate(code, _context, userGesture);
            }
            catch (Exception e) when (attempt == 0 && e is not PageScriptException)
            {
                _context = 0;
            }
        }
    }
}
