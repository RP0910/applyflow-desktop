using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Browser;

/// <summary>
/// Real clicks, keys and file choices on the jobs page, for controls that ignore scripted ones.
/// Runs on the window's thread; every await returns to it.
/// </summary>
internal sealed class DiceInput
{
    private const int ArmedForMs = 90_000;
    private readonly string _tempDir;
    private readonly Dictionary<string, Arm> _arms = [];
    private ICdp? _cdp;
    private Arm? _active;

    public DiceInput(string tempDir)
    {
        _tempDir = tempDir;
        Cleanup();
    }

    /// <summary>
    /// Turns on only the Page and DOM domains. Runtime.enable is left off, as in the Electron app: the commands used here
    /// do not need it, and a page can notice it.
    /// </summary>
    public async Task AttachAsync(ICdp cdp)
    {
        _cdp = cdp;
        cdp.On("Page.fileChooserOpened", e => _ = OnChooserAsync(e));
        await cdp.Send("Page.enable");
        await cdp.Send("DOM.enable");
    }

    public async Task<object?> HandleAsync(JsonObject req)
    {
        string Text(string key) => req[key].AsString() ?? "";
        switch (req["op"].AsString())
        {
            case "available": return await AvailableAsync();
            case "clickAt": return await ClickAtAsync(req["x"].AsNumber() ?? -1, req["y"].AsNumber() ?? -1);
            case "arm": return await ArmAsync(Text("name"), Text("base64"));
            case "wait": return await WaitAsync(Text("armId"), req["timeoutMs"].AsInt());
            case "disarm": await DisarmAsync(Text("armId")); return null;
            case "setInputFile": return await SetInputFileAsync(Text("marker"), Text("name"), Text("base64"));
            case "clickMarked": return await ClickMarkedAsync(Text("marker"));
            case "pressKey": return await PressKeyAsync(Text("key"));
            default: throw new InvalidOperationException("Unknown request.");
        }
    }

    public async Task DisarmAllAsync()
    {
        foreach (var id in _arms.Keys.ToList()) await DisarmAsync(id);
    }

    public void Cleanup()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* still open in the page; removed at the next start */ }
    }

    public static string SafeUploadName(string name)
    {
        var cleaned = Regex.Replace(name.Length == 0 ? "document.pdf" : name, @"[\\/:*?""<>|\u0000-\u001f]+", "_").TrimStart('.').Trim();
        if (cleaned.Length > 150) cleaned = cleaned[^150..];
        return cleaned.Length == 0 ? "document.pdf" : cleaned;
    }

    private Task<JsonObject> Cmd(string method, JsonObject args) =>
        _cdp?.Send(method, args) ?? throw new InvalidOperationException("The Dice page is not open.");

    private async Task<bool> AvailableAsync()
    {
        try
        {
            await Cmd("Runtime.evaluate", new JsonObject { ["expression"] = "1", ["returnByValue"] = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<bool> PressKeyAsync(string key)
    {
        if (key is not ("Escape" or "Tab")) return false;
        var code = key == "Escape" ? 27 : 9;
        foreach (var type in new[] { "keyDown", "keyUp" })
            await Cmd("Input.dispatchKeyEvent", new JsonObject { ["type"] = type, ["key"] = key, ["code"] = key, ["windowsVirtualKeyCode"] = code, ["nativeVirtualKeyCode"] = code });
        return true;
    }

    private async Task<bool> ClickAtAsync(double x, double y)
    {
        if (x is not (>= 0 and <= 20000) || y is not (>= 0 and <= 20000)) return false;
        JsonObject Mouse(string type, string button, int buttons) =>
            new() { ["type"] = type, ["x"] = x, ["y"] = y, ["modifiers"] = 0, ["pointerType"] = "mouse", ["button"] = button, ["buttons"] = buttons };
        await Cmd("Input.dispatchMouseEvent", Mouse("mouseMoved", "none", 0));
        var press = Mouse("mousePressed", "left", 1);
        press["clickCount"] = 1;
        await Cmd("Input.dispatchMouseEvent", press);
        var release = Mouse("mouseReleased", "left", 0);
        release["clickCount"] = 1;
        await Cmd("Input.dispatchMouseEvent", release);
        return true;
    }

    private string Stage(string name, string base64)
    {
        var dir = Path.Combine(_tempDir, Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, SafeUploadName(name));
        File.WriteAllBytes(path, Convert.FromBase64String(base64));
        return path;
    }

    /// <summary>The next file chooser this page opens gets this file instead of a dialog.</summary>
    private async Task<string> ArmAsync(string name, string base64)
    {
        if (_active != null) await DisarmAsync(_active.Id);
        var arm = new Arm(Guid.NewGuid().ToString(), Stage(name, base64));
        _arms[arm.Id] = arm;
        _active = arm;
        await Cmd("Page.setInterceptFileChooserDialog", new JsonObject { ["enabled"] = true });
        _ = DisarmLaterAsync(arm.Id);
        return arm.Id;
    }

    /// <summary>While armed, the person cannot open a file dialog on the page, so it must end even if the page never asks.</summary>
    private async Task DisarmLaterAsync(string armId)
    {
        await Task.Delay(ArmedForMs);
        await DisarmAsync(armId);
    }

    private async Task OnChooserAsync(JsonObject e)
    {
        var arm = _active;
        if (arm is null || arm.Handled) return;
        if (e["backendNodeId"].AsNumber() is not { } node)
        {
            arm.Error = "Dice opened a file chooser ApplyFlow could not answer.";
            return;
        }
        try
        {
            await Cmd("DOM.setFileInputFiles", new JsonObject { ["files"] = new JsonArray(arm.Path), ["backendNodeId"] = (int)node });
            arm.Handled = true;
        }
        catch (Exception ex)
        {
            arm.Error = ex.Message;
        }
        arm.Finish();
    }

    private async Task<object> WaitAsync(string armId, int timeoutMs)
    {
        if (!_arms.TryGetValue(armId, out var arm)) return new { handled = false, error = (string?)"Not armed." };
        if (!arm.Handled) await Task.WhenAny(arm.Finished, Task.Delay(Math.Clamp(timeoutMs, 0, 60_000)));
        return new { handled = arm.Handled, error = arm.Handled ? null : arm.Error };
    }

    private async Task DisarmAsync(string armId)
    {
        if (_arms.Remove(armId, out var arm)) arm.Finish();
        if (_active?.Id != armId) return;
        _active = null;
        try { await Cmd("Page.setInterceptFileChooserDialog", new JsonObject { ["enabled"] = false }); }
        catch (Exception) { /* the page is gone */ }
    }

    private static string Finder(string marker, string selector) => $$"""
        (() => {
          const sel = '{{selector}}[data-applyflow-upload="{{marker}}"]';
          const visit = (root) => {
            const hit = root.querySelector(sel);
            if (hit) return hit;
            for (const el of root.querySelectorAll('*')) if (el.shadowRoot) { const h = visit(el.shadowRoot); if (h) return h; }
            return null;
          };
          return visit(document);
        })()
        """;

    private static bool IsMarker(string marker) => Regex.IsMatch(marker, "^[A-Za-z0-9_-]{6,64}$");

    private async Task<bool> ClickMarkedAsync(string marker)
    {
        if (!IsMarker(marker)) return false;
        var reply = await Cmd("Runtime.evaluate", new JsonObject
        {
            ["expression"] = $"(() => {{ const el = {Finder(marker, "")}; if (!el) return false; el.click(); return true; }})()",
            ["returnByValue"] = true,
            ["userGesture"] = true,
        });
        return reply["result"]?["value"].AsBool() == true;
    }

    private async Task<bool> SetInputFileAsync(string marker, string name, string base64)
    {
        if (!IsMarker(marker)) return false;
        var path = Stage(name, base64);
        var reply = await Cmd("Runtime.evaluate", new JsonObject { ["expression"] = Finder(marker, "input[type=\"file\"]"), ["returnByValue"] = false });
        var objectId = reply["result"]?["objectId"].AsString();
        if (string.IsNullOrEmpty(objectId) || reply["result"]?["subtype"].AsString() != "node") return false;
        try
        {
            await Cmd("DOM.setFileInputFiles", new JsonObject { ["files"] = new JsonArray(path), ["objectId"] = objectId });
            return true;
        }
        finally
        {
            try { await Cmd("Runtime.releaseObject", new JsonObject { ["objectId"] = objectId }); }
            catch (Exception) { /* the page is gone */ }
        }
    }

    private sealed class Arm(string id, string path)
    {
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id { get; } = id;
        public string Path { get; } = path;
        public bool Handled { get; set; }
        public string? Error { get; set; }
        public Task Finished => _finished.Task;
        public void Finish() => _finished.TrySetResult();
    }
}
