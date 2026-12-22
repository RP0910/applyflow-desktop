using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Claude;

/// <summary>One page of the separate Chrome.</summary>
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
        _world = new IsolatedWorld(cdp, "applyflow-claude");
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
        // Accepting "Leave site?" lets the next chat open. Any other dialog in the hidden tab is dismissed.
        cdp.On("Page.javascriptDialogOpening", e =>
            _ = ChromeHost.Quietly(Send("Page.handleJavaScriptDialog", new JsonObject { ["accept"] = e["type"].AsString() == "beforeunload" })));
        cdp.On("Page.frameRequestedNavigation", e =>
        {
            if (IsMain(e) && e["url"].AsString() is { } url && !ClaudeSite.WorkerAllowed(url)) _ = ChromeHost.Quietly(Send("Page.stopLoading"));
        });
    }

    public int Id { get; } = ++_lastId;
    public string Target { get; }
    public string SessionId { get; }
    public string Url { get; private set; } = "about:blank";
    /// <summary>The Windows handle, when ApplyFlow has to bring this window to the front.</summary>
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
        void OnLoad(Exception? error)
        {
            if (error != null) loaded.TrySetException(error);
            // A cancelled leave also reports "stopped loading", while the tab is still on the old chat. That is not the new page.
            else if (sent && (reload || SamePage(url) || Url != before)) loaded.TrySetResult();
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
                    if (!reload && SamePage(url)) loaded.TrySetResult();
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

    /// <summary>Returns true when Chrome dropped the navigation (ERR_ABORTED), for example because the page asked to stay.</summary>
    private async Task<bool> NavigateAsync(string url)
    {
        var error = (await Send("Page.navigate", new JsonObject { ["url"] = url }))["errorText"].AsString() ?? "";
        var aborted = error.Contains("ERR_ABORTED", StringComparison.OrdinalIgnoreCase);
        return error.Length == 0 || aborted ? aborted : throw new InvalidOperationException(error);
    }

    public Task ClearSiteAsync(string origin) => Send("Storage.clearDataForOrigin", new JsonObject { ["origin"] = origin, ["storageTypes"] = "all" });

    public Task TryNavigateAsync(string url) => ChromeHost.Quietly(NavigateAsync(url));

    /// <summary>In the page's own world, because that is where a streaming reply registers its "leave site?" handler.</summary>
    public Task PrepareForNavigationAsync() =>
        _closed || !ClaudeSite.IsClaudeUrl(Url) ? Task.CompletedTask : _cdp.Evaluate(ClaudeSite.ReleaseUnload, userGesture: true);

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

    private static InvalidOperationException Gone() => new("The Claude.ai window closed.");

    private bool IsMain(JsonObject e) => _world.MainFrame.Length == 0 || e["frameId"].AsString() is not { } frame || frame == _world.MainFrame;

    private bool SamePage(string url) => Url == url || ClaudeSite.SamePath(Url, url);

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
        catch (InvalidOperationException) { /* the page is closing */ }
    }

    private void OnResponse(JsonObject e)
    {
        if (e["type"].AsString() != "Document" || !IsMain(e) || e["response"] is not JsonObject response) return;
        Challenged = (response["headers"] as JsonObject)?.Any(h =>
            h.Key.Equals("cf-mitigated", StringComparison.OrdinalIgnoreCase) && (h.Value.AsString() ?? "").Contains("challenge", StringComparison.OrdinalIgnoreCase)) == true;
        _host.NoteResponse(new ClaudeResponse(Id, response["url"].AsString() ?? Url, response["status"].AsInt(), Challenged), _source);
    }
}
