using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Claude;

internal sealed class ChromeTab : IClaudeTab
{
    private static int _lastId;
    private readonly ChromeHost _host;
    private readonly ICdp _cdp;
    private readonly string _source;
    private readonly bool _background;
    private readonly IsolatedWorld _world;
    private readonly List<Action> _onClosed = [];
    private readonly List<Action<Exception?>> _loads = [];
    private string _title = "";
    private bool _closed;

    public ChromeTab(ChromeHost host, ICdp cdp, string target, string sessionId, string source, bool background)
    {
        _host = host;
        _cdp = cdp;
        Target = target;
        SessionId = sessionId;
        _source = source;
        _background = background;
        _world = new IsolatedWorld(cdp, host.WorldName);
        cdp.On("Page.frameNavigated", e =>
        {
            if (e["frame"] is not JsonObject frame || frame["parentId"] is not null) return;
            Url = frame["url"].AsString() ?? Url;
            _title = "";
            _ = ReadTitleAsync();
        });
        cdp.On("Page.navigatedWithinDocument", e =>
        {
            if (IsMain(e)) Url = e["url"].AsString() ?? Url;
        });
        cdp.On("Page.frameStoppedLoading", e =>
        {
            if (IsMain(e)) _ = SettleLoadsAsync();
        });
        cdp.On("Page.loadEventFired", e => _ = SettleLoadsAsync());
        cdp.On("Network.responseReceived", OnResponse);
        if (!background) return;
        cdp.On("Page.javascriptDialogOpening", e =>
            _ = ChromeHost.Quietly(Send("Page.handleJavaScriptDialog", new JsonObject { ["accept"] = e["type"].AsString() == "beforeunload" })));
        cdp.On("Page.frameRequestedNavigation", e =>
        {
            if (IsMain(e) && e["url"].AsString() is { } url && !_host.WorkerAllowed(url)) _ = ChromeHost.Quietly(Send("Page.stopLoading"));
        });
    }

    public int Id { get; } = ++_lastId;
    public string Target { get; }
    public string SessionId { get; }
    public string Url { get; private set; } = "about:blank";
    public IntPtr Handle { get; set; }
    public bool Challenged { get; set; }
    public bool IsClosed => _closed || !_host.IsAlive;
    public bool OnChallengePage => !IsClosed && (Challenged || Navigation.IsChallengeTitle(_title));

    public async Task StartAsync()
    {
        await Send("Page.enable");
        await Send("Network.enable");
        if (await _world.ReadFrameAsync() is { Length: > 0 } url) Url = url;
    }

    public async Task LoadAsync(string url, int timeoutMs)
    {
        var reload = SamePage(url);
        var before = Url;
        var sent = false;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        void OnLoad(Exception? error)
        {
            if (error != null) loaded.TrySetException(error);
            else
            {
                finished = true;
                if (sent && (reload || SamePage(url) || Url != before)) loaded.TrySetResult();
            }
        }
        async Task GoAsync()
        {
            try
            {
                for (var attempt = 0; attempt < 2 && !loaded.Task.IsCompleted; attempt++)
                {
                    if (attempt > 0) await Task.Delay(500);
                    var aborted = await NavigateAsync(url);
                    sent = true;
                    if (finished && (reload || SamePage(url) || Url != before)) loaded.TrySetResult();
                    else if (await AlreadyLoadedAsync(url, before, reload)) loaded.TrySetResult();
                    if (!aborted) return;
                }
            }
            catch (Exception e) { loaded.TrySetException(e); }
        }
        _loads.Add(OnLoad);
        try
        {
            _ = GoAsync();
            await loaded.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("Could not open Claude.ai before the time limit.");
        }
        finally
        {
            _loads.Remove(OnLoad);
        }
    }

    private async Task<bool> NavigateAsync(string url)
    {
        var error = (await Send("Page.navigate", new JsonObject { ["url"] = url }))["errorText"].AsString() ?? "";
        var aborted = error.Contains("ERR_ABORTED", StringComparison.OrdinalIgnoreCase);
        return error.Length == 0 || aborted ? aborted : throw new InvalidOperationException(error);
    }

    public Task ClearSiteAsync(string origin) => Send("Storage.clearDataForOrigin", new JsonObject { ["origin"] = origin, ["storageTypes"] = "all" });

    public Task TryNavigateAsync(string url) => ChromeHost.Quietly(NavigateAsync(url));

    public Task PrepareForNavigationAsync() =>
        _closed || !_host.IsSiteUrl(Url) ? Task.CompletedTask : _cdp.Evaluate(ClaudeSite.ReleaseUnload, userGesture: true);

    public Task<JsonNode?> RunAsync(string code, bool userGesture = false) =>
        _closed ? Task.FromException<JsonNode?>(Gone()) : _world.RunAsync(code, userGesture);

    public void Focus()
    {
        if (IsClosed) return;
        _ = ChromeHost.Quietly(Send("Page.bringToFront"));
        _ = _host.RaiseAsync(this);
    }

    public void Close()
    {
        if (!IsClosed) _host.CloseTarget(Target);
    }

    public void OnClosed(Action callback)
    {
        if (_closed) callback();
        else _onClosed.Add(callback);
    }

    public void MarkClosed()
    {
        if (_closed) return;
        _closed = true;
        foreach (var load in _loads.ToList()) load(Gone());
        foreach (var callback in _onClosed) callback();
    }

    public void OnInfo(string? url)
    {
        if (!string.IsNullOrEmpty(url)) Url = url;
        _ = ReadTitleAsync();
    }

    private Task<JsonObject> Send(string method, JsonObject? args = null) =>
        _closed ? Task.FromException<JsonObject>(Gone()) : _cdp.Send(method, args);

    private static InvalidOperationException Gone() => new("The chat window closed.");

    private bool IsMain(JsonObject e) => _world.MainFrame.Length == 0 || e["frameId"].AsString() is not { } frame || frame == _world.MainFrame;

    private bool SamePage(string url) => Url == url || ClaudeSite.SamePath(Url, url);

    private async Task<bool> AlreadyLoadedAsync(string url, string before, bool reload)
    {
        try
        {
            var state = (await RunAsync("document.readyState")).AsString();
            if (state is not "interactive" and not "complete") return false;
            var href = (await RunAsync("location.href")).AsString() ?? Url;
            if (!string.IsNullOrEmpty(href)) Url = href;
            return reload || SamePage(url) || (!string.IsNullOrEmpty(href) && href != before && !href.Equals("about:blank", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task SettleLoadsAsync()
    {
        await ReadTitleAsync();
        foreach (var load in _loads.ToList()) load(null);
    }

    private async Task ReadTitleAsync()
    {
        if (_closed) return;
        try
        {
            var history = await _cdp.Send("Page.getNavigationHistory");
            if (history["entries"] is JsonArray entries && history["currentIndex"].AsInt(-1) is var i && i >= 0 && i < entries.Count) _title = entries[i]?["title"].AsString() ?? "";
        }
        catch (InvalidOperationException) { }
    }

    private void OnResponse(JsonObject e)
    {
        if (e["type"].AsString() != "Document" || !IsMain(e) || e["response"] is not JsonObject response) return;
        Challenged = (response["headers"] as JsonObject)?.Any(h =>
            h.Key.Equals("cf-mitigated", StringComparison.OrdinalIgnoreCase) && (h.Value.AsString() ?? "").Contains("challenge", StringComparison.OrdinalIgnoreCase)) == true;
        _host.NoteResponse(new ClaudeResponse(Id, response["url"].AsString() ?? Url, response["status"].AsInt(), Challenged), _source);
    }
}
