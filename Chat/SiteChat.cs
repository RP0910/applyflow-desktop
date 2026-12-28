using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Chat;

internal sealed class SiteChat
{
    private const int OpenLimitMs = 60_000;

    private readonly ChatSite _site;
    private readonly Action<ClaudeStatus> _emit;
    private readonly Func<Task<IClaudeBrowser>> _openBrowser;
    private readonly Diagnostics _diagnostics;
    private readonly string _pageApi;
    private readonly HashSet<string> _cancelled = [];
    private readonly Dictionary<string, (string Url, long At)> _slots = [];
    private IClaudeBrowser? _browser;
    private Task<IClaudeBrowser>? _launching;
    private ClaudeTabGuard? _worker;
    private IClaudeTab? _login;
    private bool _loginStarting;
    private bool _userSignedOut;
    private bool _disposed;
    private long? _lastLoad;
    private Task _tail = Task.CompletedTask;
    private string _jobStep = "";

    public SiteChat(ChatSite site, Action<ClaudeStatus> emit, Func<Task<IClaudeBrowser>> openBrowser, Diagnostics diagnostics, string pageApi)
    {
        _site = site;
        _emit = emit;
        _openBrowser = openBrowser;
        _diagnostics = diagnostics;
        _pageApi = pageApi;
        Status = new ClaudeStatus("checking", $"Checking {_site.Label}…", null);
    }

    public ChatSite Site => _site;
    public ClaudeStatus Status { get; private set; }

    private string Challenge => $"{_site.Label} wants a quick security check. Open GPTs and finish it in the window that opens. ApplyFlow will not bypass it.";
    private string SignIn => $"Finish signing in to {_site.Label}. ApplyFlow will not complete a CAPTCHA or security check for you.";
    private string Unavailable => "Google blocked Gemini for this signed-in session. Gemini is available in the US, and a signed-out Gemini page can open on this VPN, but Google is placing this connection in a country where signed-in Gemini is unavailable. Switch the VPN to a US server that Google recognizes as the United States, then open Gemini again.";
    private string SignedOut => _site.AllowAnonymous
        ? $"{_site.Label} is not ready. Open GPTs and connect it."
        : $"Signed out of {_site.Label}. Open GPTs to sign in again.";

    public async Task RunChecksAsync()
    {
        await Task.Delay(2_500);
        while (!_disposed)
        {
            ScheduleCheck();
            await Task.Delay(90_000);
        }
    }

    public Task CloseAsync()
    {
        _disposed = true;
        return _browser?.CloseAsync() ?? Task.CompletedTask;
    }

    private string Stamp() => JsonUtil.Iso(DateTime.UtcNow);
    private string Partition => _browser?.Partition ?? $"chrome:applyflow-{_site.Id}";
    private bool LoginOpen => _loginStarting || _login is { IsClosed: false };
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string Redact(string url) => Regex.Replace(url, @"/(chat|app)/[^/?#]+", "/$1/…", RegexOptions.IgnoreCase);

    private void Emit(string state, string detail, bool stamp = true)
    {
        Status = new ClaudeStatus(state, detail, stamp ? Stamp() : Status.CheckedAt);
        if (!_disposed) _emit(Status);
    }

    private async Task<T> Enqueue<T>(Func<Task<T>> work)
    {
        var before = _tail;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tail = done.Task;
        await before;
        try { return await work(); }
        finally { done.SetResult(); }
    }

    private Task Enqueue(Func<Task> work) => Enqueue(async () => { await work(); return true; });

    private static async Task Quietly(Task work)
    {
        try { await work; }
        catch (Exception) { }
    }

    private void ScheduleCheck() => _ = Enqueue(CheckStatusAsync);

    private Task<IClaudeBrowser> GetBrowserAsync()
    {
        if (_browser is { IsAlive: true } running) return Task.FromResult(running);
        if (_browser != null && _launching is null)
        {
            _ = _browser.CloseAsync();
            _browser = null;
            _worker = null;
        }
        return _launching ??= LaunchAsync();
    }

    private async Task<IClaudeBrowser> LaunchAsync()
    {
        try
        {
            await Task.Yield();
            var browser = await _openBrowser();
            if (_disposed)
            {
                await browser.CloseAsync();
                throw new InvalidOperationException("ApplyFlow is closing.");
            }
            _browser = browser;
            _worker = null;
            return browser;
        }
        finally { _launching = null; }
    }

    private async Task<ClaudeTabGuard> EnsureWorkerAsync()
    {
        var browser = await GetBrowserAsync();
        if (_worker is { IsClosed: false } open) return open;
        var tab = await ClaudeTabGuard.Limit(browser.OpenWorkerAsync(), OpenLimitMs, $"{_site.Label} could not open its background tab.", TimeProvider.System);
        return _worker = new ClaudeTabGuard(tab, TimeProvider.System);
    }

    private void RecycleWorker()
    {
        var stuck = _worker;
        _worker = null;
        _lastLoad = null;
        if (stuck is { IsClosed: false }) stuck.Close();
    }

    private async Task OpenPageAsync(IClaudeTab tab, string url, int timeoutMs)
    {
        if (!_site.SamePath(tab.Url, url)) await Quietly(tab.PrepareForNavigationAsync());
        try { await tab.LoadAsync(url, timeoutMs); }
        catch (Exception e)
        {
            if (!_site.IsSiteUrl(tab.Url)) throw;
            _diagnostics.Record(Partition, $"{_site.Id} chat", "navigation-error", Redact(tab.Url), $"Page load event late ({e.Message}); continuing because the tab is on {_site.Label}");
        }
    }

    private async Task EnsureApiAsync(IClaudeTab tab)
    {
        var probe = $"typeof globalThis.{_site.PageGlobal}===\"object\"&&typeof globalThis.{_site.PageGlobal}.snapshot===\"function\"";
        var ready = false;
        try { ready = (await tab.RunAsync(probe)).AsBool() == true; }
        catch (Exception) { }
        if (!ready) await tab.RunAsync(_pageApi);
    }

    private async Task<PageSnap> SnapAsync(IClaudeTab tab)
    {
        var href = tab.Url;
        if (tab.OnChallengePage) return PageSnap.Blank(href) with { Challenge = true, Model = _site.Model };
        if (!_site.IsSiteUrl(href) && !_site.OnSignInPage(href))
            return PageSnap.Blank(href) with { Model = _site.Model, SignedOut = _site.OnSignInPage(href) };
        try
        {
            await EnsureApiAsync(tab);
            var snap = PageSnap.From(await tab.RunAsync($"globalThis.{_site.PageGlobal}.snapshot()"), href);
            return snap with { Model = snap.Model is { Length: > 0 } model && model != "claude.ai" ? model : _site.Model };
        }
        catch (Exception e) when (e is not StuckException)
        {
            return PageSnap.Blank(href) with { Model = _site.Model, SignedOut = _site.OnSignInPage(href) };
        }
    }

    private bool IsGemini => _site.Host == "gemini.google.com";

    private static bool IsGeminiChat(string href) =>
        Uri.TryCreate(href, UriKind.Absolute, out var url)
        && url.AbsolutePath.StartsWith("/app", StringComparison.OrdinalIgnoreCase);

    private bool SignedIn(PageSnap snap) =>
        snap.Composer && !snap.Challenge && !snap.Unavailable && _site.IsSiteUrl(snap.Href) && !_site.OnSignInPage(snap.Href)
        && (_site.AllowAnonymous || !snap.SignedOut)
        && (!IsGemini || IsGeminiChat(snap.Href));

    private async Task<PageSnap> WaitForStableAsync(IClaudeTab tab)
    {
        var snap = await SnapAsync(tab);
        var deadline = Now() + (IsGemini ? 8_000 : 1_200);
        while (Now() < deadline)
        {
            if (snap.Unavailable || snap.Challenge || snap.SignedOut) return snap;
            await Task.Delay(400);
            snap = await SnapAsync(tab);
        }
        return snap;
    }

    private async Task CheckStatusAsync()
    {
        if (_disposed || LoginOpen) return;
        if (_userSignedOut || Status.State == "signed_out") return;
        var showWait = Status.State != "ready";
        if (showWait) Emit("checking", $"Checking {_site.Label}…", stamp: false);
        try
        {
            var tab = await EnsureWorkerAsync();
            if (!_site.IsSiteUrl(tab.Url) || _lastLoad is not { } loaded || Now() - loaded > 10 * 60_000)
            {
                if (showWait) Emit("connecting", $"Opening {_site.Label}…", stamp: false);
                await OpenPageAsync(tab, _site.Home, 45_000);
                _lastLoad = Now();
            }
            var snap = await SnapAsync(tab);
            for (var i = 0; i < 20 && !SignedIn(snap) && !snap.SignedOut && !snap.Challenge && !snap.Unavailable; i++)
            {
                await Task.Delay(400);
                snap = await SnapAsync(tab);
            }
            if (snap.Unavailable)
            {
                await OpenPageAsync(tab, _site.Home, 45_000);
                _lastLoad = Now();
                snap = await WaitForStableAsync(tab);
                if (snap.Unavailable)
                {
                    Emit("error", Unavailable);
                    return;
                }
            }
            if (snap.Challenge)
            {
                Emit("error", Challenge);
                return;
            }
            if (SignedIn(snap))
            {
                snap = await WaitForStableAsync(tab);
                if (snap.Unavailable)
                {
                    Emit("error", Unavailable);
                    return;
                }
                if (SignedIn(snap)) Emit("ready", "Connected");
                else if (snap.SignedOut || _site.OnSignInPage(snap.Href))
                {
                    _userSignedOut = true;
                    Emit("signed_out", $"Signed out. Open GPTs to sign in to {_site.Label}.");
                }
                else Emit("error", $"Could not confirm the {_site.Label} session. Open GPTs to connect it.");
                return;
            }
            else if (snap.SignedOut || _site.OnSignInPage(snap.Href))
            {
                _userSignedOut = true;
                if (_site.OnSignInPage(tab.Url)) await Quietly(tab.LoadAsync("about:blank", 5_000));
                Emit("signed_out", $"Signed out. Open GPTs to sign in to {_site.Label}.");
            }
            else Emit("error", $"Could not confirm the {_site.Label} session. Open GPTs to connect it.");
        }
        catch (Exception e)
        {
            if (e is StuckException) RecycleWorker();
            Emit("error", e.Message);
        }
    }

    public void OpenLogin()
    {
        if (_disposed || _loginStarting) return;
        if (_login is { IsClosed: false } open)
        {
            open.Focus();
            return;
        }
        var closeWhenReady = _userSignedOut || Status.State != "ready";
        _loginStarting = true;
        if (closeWhenReady) Emit("connecting", SignIn, stamp: false);
        _ = Enqueue(() => Quietly(_worker is { IsClosed: false } tab ? tab.LoadAsync("about:blank", 5_000) : Task.CompletedTask));
        _ = StartLoginAsync(closeWhenReady);
    }

    private async Task StartLoginAsync(bool closeWhenReady)
    {
        try
        {
            var browser = await GetBrowserAsync();
            var tab = await browser.OpenLoginAsync(_userSignedOut || Status.State == "signed_out" ? _site.Login : _site.Home);
            if (_disposed)
            {
                tab.Close();
                return;
            }
            _loginStarting = false;
            if (!tab.IsClosed)
            {
                _login = tab;
                _ = WatchLoginAsync(tab, closeWhenReady);
            }
            tab.OnClosed(() =>
            {
                if (_login == tab) _login = null;
                if (_disposed) return;
                if (_userSignedOut && Status.State != "ready") Emit("signed_out", SignedOut);
                ScheduleCheck();
            });
        }
        catch (Exception e)
        {
            Emit("error", $"Could not open the {_site.Label} window: {e.Message}");
        }
        finally { _loginStarting = false; }
    }

    private async Task WatchLoginAsync(IClaudeTab tab, bool closeWhenReady)
    {
        while (!_disposed && !tab.IsClosed)
        {
            PageSnap? page = null;
            try { page = await SnapAsync(tab); }
            catch (Exception) { }
            if (_disposed || tab.IsClosed) return;
            if (page is { Unavailable: true })
            {
                Emit("error", Unavailable, stamp: false);
                await Task.Delay(1_500);
                continue;
            }
            if (page is not null && SignedIn(page))
            {
                page = await WaitForStableAsync(tab);
                if (_disposed || tab.IsClosed) return;
                if (page.Unavailable)
                {
                    Emit("error", Unavailable, stamp: false);
                    await Task.Delay(1_500);
                    continue;
                }
                if (!SignedIn(page)) continue;
                _userSignedOut = false;
                Emit("ready", "Connected");
                if (closeWhenReady)
                {
                    tab.Close();
                    return;
                }
                await Task.Delay(1_500);
                continue;
            }
            Emit("connecting", page is { Challenge: true } ? Challenge : SignIn, stamp: false);
            await Task.Delay(1_500);
        }
    }

    public Task SignOutAsync()
    {
        _userSignedOut = true;
        var open = _login;
        _login = null;
        if (open is { IsClosed: false }) open.Close();
        return Enqueue(async () =>
        {
            Emit("checking", $"Signing out of {_site.Label}…", stamp: false);
            try { await (await GetBrowserAsync()).ResetAsync(); }
            catch (Exception e) { _diagnostics.Record(Partition, "settings", "session-reset", detail: $"Not completed: {e.Message}"); }
            _slots.Clear();
            RecycleWorker();
            Emit("signed_out", SignedOut);
        });
    }

    public void Cancel(string requestId)
    {
        if (requestId.Length == 0) return;
        _cancelled.Add(requestId);
        if (_worker is { IsClosed: false } tab)
            _ = Quietly(tab.RunAsync($"globalThis.{_site.PageGlobal} && globalThis.{_site.PageGlobal}.clickStop()", userGesture: true));
    }

    public Task<ChatResult> CompleteAsync(JsonObject req) => Enqueue(async () =>
    {
        var job = ChatJob.From(req);
        try
        {
            var result = await RunJobAsync(job);
            if (!result.Ok && result.Code != "cancelled")
                _diagnostics.Record(Partition, $"{_site.Id} chat", "chat-failed", _worker is { IsClosed: false } tab ? Redact(tab.Url) : null, $"{_jobStep} → {result.Code}: {result.Detail}");
            return result;
        }
        finally { _cancelled.Remove(job.RequestId); }
    });

    private async Task<ChatResult> RunJobAsync(ChatJob job)
    {
        if (string.IsNullOrWhiteSpace(job.Prompt)) return ChatResult.Fail("input", "The prompt was empty.");
        if (_cancelled.Contains(job.RequestId)) return ChatResult.Cancelled;
        if (LoginOpen && Status.State != "ready") return ChatResult.Fail("signed_out", $"Finish connecting {_site.Label} in the sign-in window, then try again.");
        if (Status.State != "ready") await CheckStatusAsync();
        if (_cancelled.Contains(job.RequestId)) return ChatResult.Cancelled;
        if (Status.State != "ready")
            return Status.State == "signed_out" ? ChatResult.Fail("signed_out", Status.Detail) : ChatResult.Fail("challenge", Status.Detail);

        try
        {
            var tab = await EnsureWorkerAsync();
            var reused = await OpenChatAsync(tab, job);
            if (_cancelled.Contains(job.RequestId)) return ChatResult.Cancelled;
            _jobStep = $"Waiting for the {_site.Label} message box";
            if (await WaitForComposerAsync(tab, job.RequestId) is { } blocked) return blocked;
            if (await SendAsync(tab, job) is { } notSent) return notSent;
            Emit("ready", $"Waiting for {job.Words.Answer} from {_site.Label}…");
            var before = (await SnapAsync(tab)).Assistant;
            var reply = await WaitForReplyAsync(tab, job, before, reused);
            Remember(job.SlotKey, tab.Url);
            if (!reply.Ok) return reply;
            await FinishWritingAsync(tab);
            await Quietly(tab.PrepareForNavigationAsync());
            Emit("ready", "Connected");
            return reply;
        }
        catch (Exception e)
        {
            if (_cancelled.Contains(job.RequestId)) return ChatResult.Cancelled;
            if (e is StuckException)
            {
                RecycleWorker();
                Emit("ready", "Connected");
                return ChatResult.Fail("input", $"{e.Message} ApplyFlow is retrying in a fresh {_site.Label} tab.");
            }
            Emit("error", e.Message);
            return ChatResult.Fail(e.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ? "timeout" : "input", e.Message);
        }
    }

    private async Task<bool> OpenChatAsync(ClaudeTabGuard tab, ChatJob job)
    {
        var saved = FindSlot(job.SlotKey);
        if (saved != null)
        {
            Emit("ready", $"Continuing {job.Words.Subject} chat on {_site.Label}…");
            if (tab.Url != saved) await OpenPageAsync(tab, saved, 30_000);
        }
        else
        {
            Emit("ready", $"Starting a new {_site.Label} chat…");
            await OpenPageAsync(tab, _site.Home, 25_000);
            await EnsureApiAsync(tab);
            await Quietly(tab.RunAsync($"globalThis.{_site.PageGlobal}.newChat && globalThis.{_site.PageGlobal}.newChat()", userGesture: true));
            await Task.Delay(600);
            await Quietly(tab.RunAsync($"globalThis.{_site.PageGlobal}.clearComposer && globalThis.{_site.PageGlobal}.clearComposer()", userGesture: true));
        }
        _lastLoad = Now();
        return saved != null;
    }

    private async Task<ChatResult?> WaitForComposerAsync(IClaudeTab tab, string requestId)
    {
        var deadline = Now() + 45_000;
        var signedOutPolls = 0;
        while (Now() < deadline)
        {
            if (_cancelled.Contains(requestId)) return ChatResult.Cancelled;
            var snap = await SnapAsync(tab);
            if (snap.Challenge) return ChatResult.Fail("challenge", Challenge);
            if (snap.Unavailable) return ChatResult.Fail("challenge", Unavailable);
            if (snap.UsageLimited) return ChatResult.Fail("limit", $"{_site.Label} is out of messages on this account. ApplyFlow will try another connected GPT.");
            if (SignedIn(snap) || (snap.Composer && !snap.SignedOut && !snap.Unavailable && _site.IsSiteUrl(snap.Href))) return null;
            if ((snap.SignedOut || _site.OnSignInPage(snap.Href)) && ++signedOutPolls >= 3)
                return ChatResult.Fail("signed_out", $"{_site.Label} is signed out. Connect it on the GPTs page.");
            await Task.Delay(400);
        }
        return ChatResult.Fail("input", $"{_site.Label} did not show the message box. Connect it on the GPTs page and try again.");
    }

    private async Task<ChatResult?> SendAsync(IClaudeTab tab, ChatJob job)
    {
        Emit("ready", $"Sending {job.Words.Request} to {_site.Label}…");
        var inserted = await tab.RunAsync($"globalThis.__afPrompt = {JsonUtil.Stringify(job.Prompt)}; globalThis.{_site.PageGlobal}.insert()", userGesture: true);
        if (inserted.AsBool() != true)
        {
            var blocked = await SnapAsync(tab);
            await Quietly(tab.RunAsync($"globalThis.{_site.PageGlobal}.clearComposer && globalThis.{_site.PageGlobal}.clearComposer()", userGesture: true));
            if (blocked.PromptTooLong) return ChatResult.Fail("input", $"{_site.Label} rejected the prompt because it is too long.");
            if (blocked.UsageLimited) return ChatResult.Fail("limit", $"{_site.Label} is out of messages on this account. ApplyFlow will try another connected GPT.");
            return ChatResult.Fail("input", $"{_site.Label} did not accept the prompt in the message box.");
        }
        if ((await SnapAsync(tab)).PromptTooLong)
        {
            await Quietly(tab.RunAsync($"globalThis.{_site.PageGlobal}.clearComposer && globalThis.{_site.PageGlobal}.clearComposer()", userGesture: true));
            return ChatResult.Fail("input", $"{_site.Label} rejected the prompt because it is too long.");
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(600);
            if ((await tab.RunAsync($"globalThis.{_site.PageGlobal}.clickSend()", userGesture: true)).AsBool() == true) return null;
        }
        if ((await SnapAsync(tab)).PromptTooLong)
        {
            await Quietly(tab.RunAsync($"globalThis.{_site.PageGlobal}.clearComposer && globalThis.{_site.PageGlobal}.clearComposer()", userGesture: true));
            return ChatResult.Fail("input", $"{_site.Label} rejected the prompt because it is too long.");
        }
        return ChatResult.Fail("input", $"{_site.Label} did not enable Send. Connect it again on the GPTs page if the session expired.");
    }

    private async Task<ChatResult> WaitForReplyAsync(IClaudeTab tab, ChatJob job, string before, bool reused)
    {
        var deadline = Now() + job.TimeoutMs;
        var stale = reused ? ClaudeReply.ParseJson(before, job.Prompt) : null;
        var prior = ClaudeReply.Flat(before);
        var saw = false;
        var stable = 0;
        string? lastJson = null;
        var snap = PageSnap.Blank("") with { Model = _site.Model };

        string? JsonOnPage()
        {
            var found = ClaudeReply.ParseJson(snap.Assistant, job.Prompt);
            return found != null && ClaudeReply.Parses(found) && (found != stale || snap.Fresh) ? found : null;
        }

        while (Now() < deadline)
        {
            if (_cancelled.Contains(job.RequestId))
            {
                await Quietly(tab.RunAsync($"globalThis.{_site.PageGlobal} && globalThis.{_site.PageGlobal}.clickStop()", userGesture: true));
                return ChatResult.Cancelled;
            }
            snap = await SnapAsync(tab);
            if (snap.Challenge) return ChatResult.Fail("challenge", Challenge);
            if (snap.SignedOut && !_site.AllowAnonymous) return ChatResult.Fail("signed_out", $"{_site.Label} signed out while writing. Connect it again on the GPTs page.");
            var body = ClaudeReply.Body(snap.Assistant, job.Prompt);
            if (snap.Stop || (body.Length > 0 ? body : ClaudeReply.Flat(snap.Assistant)) is { Length: >= 24 } text && text != prior) saw = true;
            var json = JsonOnPage();
            stable = json != null && json == lastJson ? stable + 1 : 0;
            lastJson = json;
            if (json != null && stable >= (snap.Stop ? 1 : 2)) return ChatResult.Answer(json, _site.Model);
            if (snap.UsageLimited && json is null) return ChatResult.Fail("limit", $"{_site.Label} is out of messages on this account. ApplyFlow will try another connected GPT.");
            await Task.Delay(700);
        }

        if (JsonOnPage() is { } late) return ChatResult.Answer(late, _site.Model);
        if (snap.UsageLimited) return ChatResult.Fail("limit", $"{_site.Label} is out of messages on this account. ApplyFlow will try another connected GPT.");
        return ChatResult.Fail("timeout", saw
            ? $"{_site.Label} finished on screen but ApplyFlow could not read the JSON. Try Tailor again."
            : $"{_site.Label} did not start a reply.");
    }

    private async Task FinishWritingAsync(IClaudeTab tab)
    {
        var deadline = Now() + 20_000;
        while (Now() < deadline)
        {
            var snap = await SnapAsync(tab);
            if (!snap.Stop || snap.Challenge) return;
            await Task.Delay(700);
        }
        await Quietly(tab.RunAsync($"globalThis.{_site.PageGlobal} && globalThis.{_site.PageGlobal}.clickStop()", userGesture: true));
    }

    private string? FindSlot(string key) =>
        _slots.TryGetValue(key, out var slot) && Now() - slot.At <= 30 * 60_000 ? slot.Url : null;

    private void Remember(string key, string url)
    {
        if (_site.IsSiteUrl(url) && !_site.SamePath(url, _site.Home))
            _slots[key] = (url, Now());
    }
}
