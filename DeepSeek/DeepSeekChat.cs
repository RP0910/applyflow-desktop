using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.DeepSeek;

internal sealed class DeepSeekChat
{
    private const int OpenLimitMs = 60_000;
    private const string Challenge = "DeepSeek wants a quick security check. Click the DeepSeek Chat indicator and finish it in the window that opens. ApplyFlow will not bypass it.";
    private const string SignIn = "Finish signing in to DeepSeek Chat. ApplyFlow will not complete a CAPTCHA or security check for you.";
    private const string SignedOut = "Signed out of DeepSeek Chat. Click the indicator to sign in again.";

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

    public DeepSeekChat(Action<ClaudeStatus> emit, Func<Task<IClaudeBrowser>> openBrowser, Diagnostics diagnostics, string pageApi)
    {
        _emit = emit;
        _openBrowser = openBrowser;
        _diagnostics = diagnostics;
        _pageApi = pageApi;
    }

    public ClaudeStatus Status { get; private set; } = new("checking", "Checking DeepSeek Chat…", null);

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
    private string Partition => _browser?.Partition ?? "chrome:applyflow-deepseek";
    private bool LoginOpen => _loginStarting || _login is { IsClosed: false };
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string Redact(string url) => Regex.Replace(url, "/chat/s/[0-9a-z-]+", "/chat/s/…", RegexOptions.IgnoreCase);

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
        var tab = await ClaudeTabGuard.Limit(browser.OpenWorkerAsync(), OpenLimitMs, "DeepSeek Chat could not open its background tab.", TimeProvider.System);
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
        if (!DeepSeekSite.SamePath(tab.Url, url)) await Quietly(tab.PrepareForNavigationAsync());
        try { await tab.LoadAsync(url, timeoutMs); }
        catch (Exception e)
        {
            if (!DeepSeekSite.IsDeepSeekUrl(tab.Url)) throw;
            _diagnostics.Record(Partition, "deepseek chat", "navigation-error", Redact(tab.Url), $"Page load event late ({e.Message}); continuing because the tab is on DeepSeek");
        }
    }

    private async Task EnsureApiAsync(IClaudeTab tab)
    {
        const string probe = "typeof globalThis.__afDeepSeek===\"object\"&&typeof globalThis.__afDeepSeek.snapshot===\"function\"";
        var ready = false;
        try { ready = (await tab.RunAsync(probe)).AsBool() == true; }
        catch (Exception) { }
        if (!ready) await tab.RunAsync(_pageApi);
    }

    private async Task<PageSnap> SnapAsync(IClaudeTab tab)
    {
        var href = tab.Url;
        if (tab.OnChallengePage) return PageSnap.Blank(href) with { Challenge = true, Model = "deepseek" };
        if (!DeepSeekSite.IsDeepSeekUrl(href) && !DeepSeekSite.OnSignInPage(href)) return PageSnap.Blank(href) with { Model = "deepseek", SignedOut = DeepSeekSite.OnSignInPage(href) };
        try
        {
            await EnsureApiAsync(tab);
            var snap = PageSnap.From(await tab.RunAsync("globalThis.__afDeepSeek.snapshot()"), href);
            return snap with { Model = snap.Model is { Length: > 0 } model && model != "claude.ai" ? model : "deepseek" };
        }
        catch (Exception e) when (e is not StuckException)
        {
            return PageSnap.Blank(href) with { Model = "deepseek", SignedOut = DeepSeekSite.OnSignInPage(href) };
        }
    }

    private static bool SignedIn(PageSnap snap) =>
        snap.Composer && !snap.SignedOut && !snap.Challenge && DeepSeekSite.IsDeepSeekUrl(snap.Href) && !DeepSeekSite.OnSignInPage(snap.Href);

    private async Task CheckStatusAsync()
    {
        if (_disposed || LoginOpen) return;
        if (_userSignedOut || Status.State == "signed_out") return;
        var showWait = Status.State != "ready";
        if (showWait) Emit("checking", "Checking DeepSeek Chat…", stamp: false);
        try
        {
            var tab = await EnsureWorkerAsync();
            if (!DeepSeekSite.IsDeepSeekUrl(tab.Url) || _lastLoad is not { } loaded || Now() - loaded > 10 * 60_000)
            {
                if (showWait) Emit("connecting", "Opening DeepSeek Chat…", stamp: false);
                await OpenPageAsync(tab, DeepSeekSite.Home, 45_000);
                _lastLoad = Now();
            }
            var snap = await SnapAsync(tab);
            for (var i = 0; i < 20 && !SignedIn(snap) && !snap.SignedOut && !snap.Challenge; i++)
            {
                await Task.Delay(400);
                snap = await SnapAsync(tab);
            }
            if (snap.Challenge)
            {
                Emit("error", Challenge);
                return;
            }
            if (SignedIn(snap)) Emit("ready", "Connected");
            else if (snap.SignedOut || DeepSeekSite.OnSignInPage(snap.Href))
            {
                _userSignedOut = true;
                if (DeepSeekSite.OnSignInPage(tab.Url)) await Quietly(tab.LoadAsync("about:blank", 5_000));
                Emit("signed_out", "Signed out. Click to sign in to DeepSeek Chat.");
            }
            else Emit("error", "Could not confirm the DeepSeek Chat session. Click the indicator to sign in.");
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
            var tab = await browser.OpenLoginAsync(_userSignedOut || Status.State == "signed_out" ? DeepSeekSite.Login : DeepSeekSite.Home);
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
            Emit("error", $"Could not open the DeepSeek sign-in window: {e.Message}");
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
            if (page is not null && SignedIn(page))
            {
                if (closeWhenReady)
                {
                    await Task.Delay(900);
                    if (_disposed || tab.IsClosed) return;
                    if (!SignedIn(await SnapAsync(tab))) continue;
                }
                _userSignedOut = false;
                Emit("ready", "Connected");
                if (closeWhenReady) tab.Close();
                return;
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
            Emit("checking", "Signing out of DeepSeek Chat…", stamp: false);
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
        if (_worker is { IsClosed: false } tab) _ = Quietly(tab.RunAsync("globalThis.__afDeepSeek && globalThis.__afDeepSeek.clickStop()", userGesture: true));
    }

    public Task<ChatResult> CompleteAsync(JsonObject req) => Enqueue(async () =>
    {
        var job = ChatJob.From(req);
        try
        {
            var result = await RunJobAsync(job);
            if (!result.Ok && result.Code != "cancelled")
                _diagnostics.Record(Partition, "deepseek chat", "chat-failed", _worker is { IsClosed: false } tab ? Redact(tab.Url) : null, $"{_jobStep} → {result.Code}: {result.Detail}");
            return result;
        }
        finally { _cancelled.Remove(job.RequestId); }
    });

    private async Task<ChatResult> RunJobAsync(ChatJob job)
    {
        if (string.IsNullOrWhiteSpace(job.Prompt)) return ChatResult.Fail("input", "The prompt was empty.");
        if (_cancelled.Contains(job.RequestId)) return ChatResult.Cancelled;
        if (LoginOpen && Status.State != "ready") return ChatResult.Fail("signed_out", "Finish signing in to DeepSeek Chat in the sign-in window, then try again.");
        if (Status.State != "ready") await CheckStatusAsync();
        if (_cancelled.Contains(job.RequestId)) return ChatResult.Cancelled;
        if (Status.State != "ready")
            return Status.State == "signed_out" ? ChatResult.Fail("signed_out", Status.Detail) : ChatResult.Fail("challenge", Status.Detail);

        try
        {
            var tab = await EnsureWorkerAsync();
            var reused = await OpenChatAsync(tab, job);
            if (_cancelled.Contains(job.RequestId)) return await SettleFailureAsync(ChatResult.Cancelled);
            _jobStep = "Waiting for the DeepSeek message box";
            if (await WaitForComposerAsync(tab, job.RequestId) is { } blocked) return await SettleFailureAsync(blocked);
            if (await SendAsync(tab, job) is { } notSent) return await SettleFailureAsync(notSent);
            Emit("ready", $"Waiting for {job.Words.Answer} from DeepSeek…");
            var before = (await SnapAsync(tab)).Assistant;
            var reply = await WaitForReplyAsync(tab, job, before, reused);
            Remember(job.SlotKey, tab.Url);
            if (!reply.Ok) return await SettleFailureAsync(reply);
            await FinishWritingAsync(tab);
            await Quietly(tab.PrepareForNavigationAsync());
            Emit("ready", "Connected");
            return reply;
        }
        catch (Exception e)
        {
            if (_cancelled.Contains(job.RequestId)) return await SettleFailureAsync(ChatResult.Cancelled);
            if (e is StuckException)
            {
                RecycleWorker();
                Emit("ready", "Connected");
                return ChatResult.Fail("input", $"{e.Message} ApplyFlow is retrying in a fresh DeepSeek tab.");
            }
            Emit("error", e.Message);
            return ChatResult.Fail(e.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ? "timeout" : "input", e.Message);
        }
    }

    private Task<ChatResult> SettleFailureAsync(ChatResult result)
    {
        if (result.Code == "challenge") Emit("error", Challenge);
        else if (result.Code == "signed_out")
        {
            _userSignedOut = true;
            Emit("signed_out", result.Detail ?? SignedOut);
        }
        else if (Status.State == "ready") Emit("ready", "Connected");
        else ScheduleCheck();
        return Task.FromResult(result);
    }

    private async Task<bool> OpenChatAsync(ClaudeTabGuard tab, ChatJob job)
    {
        var saved = FindSlot(job.SlotKey);
        if (saved != null)
        {
            Emit("ready", $"Continuing {job.Words.Subject} chat on DeepSeek…");
            if (tab.Url != saved) await OpenPageAsync(tab, saved, 30_000);
        }
        else
        {
            Emit("ready", "Starting a new DeepSeek chat…");
            await OpenPageAsync(tab, DeepSeekSite.Home, 25_000);
            await EnsureApiAsync(tab);
            await Quietly(tab.RunAsync("globalThis.__afDeepSeek.newChat && globalThis.__afDeepSeek.newChat()", userGesture: true));
            await Task.Delay(600);
            await Quietly(tab.RunAsync("globalThis.__afDeepSeek.clearComposer && globalThis.__afDeepSeek.clearComposer()", userGesture: true));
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
            if (snap.UsageLimited) return ChatResult.Fail("limit", "DeepSeek Chat is out of messages on this account. Wait, then try again.");
            if (snap.Composer && !snap.SignedOut && DeepSeekSite.IsDeepSeekUrl(snap.Href)) return null;
            if ((snap.SignedOut || DeepSeekSite.OnSignInPage(snap.Href)) && ++signedOutPolls >= 3)
                return ChatResult.Fail("signed_out", "DeepSeek Chat is signed out. Sign in from the sidebar indicator.");
            await Task.Delay(400);
        }
        return ChatResult.Fail("input", "DeepSeek Chat did not show the message box. Sign in from the sidebar indicator and try again.");
    }

    private async Task<ChatResult?> SendAsync(IClaudeTab tab, ChatJob job)
    {
        Emit("ready", $"Sending {job.Words.Request} to DeepSeek…");
        var inserted = await tab.RunAsync($"globalThis.__afPrompt = {JsonUtil.Stringify(job.Prompt)}; globalThis.__afDeepSeek.insert()", userGesture: true);
        if (inserted.AsBool() != true)
        {
            var blocked = await SnapAsync(tab);
            await Quietly(tab.RunAsync("globalThis.__afDeepSeek.clearComposer && globalThis.__afDeepSeek.clearComposer()", userGesture: true));
            if (blocked.UsageLimited) return ChatResult.Fail("limit", "DeepSeek Chat is out of messages on this account. Wait, then try again.");
            return ChatResult.Fail("input", "DeepSeek Chat did not accept the prompt in the message box.");
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Task.Delay(600);
            if ((await tab.RunAsync("globalThis.__afDeepSeek.clickSend()", userGesture: true)).AsBool() == true)
            {
                await Task.Delay(800);
                if ((await SnapAsync(tab)).PromptTooLong)
                    return ChatResult.Fail("input", "DeepSeek Chat rejected the prompt because it is too long.");
                return null;
            }
        }
        if ((await SnapAsync(tab)).PromptTooLong)
            return ChatResult.Fail("input", "DeepSeek Chat rejected the prompt because it is too long.");
        return ChatResult.Fail("input", "DeepSeek Chat did not enable Send. Sign in again from the sidebar if the session expired.");
    }

    private async Task<ChatResult> WaitForReplyAsync(IClaudeTab tab, ChatJob job, string before, bool reused)
    {
        var deadline = Now() + job.TimeoutMs;
        var stale = reused ? ClaudeReply.ParseJson(before, job.Prompt) : null;
        var prior = ClaudeReply.Flat(before);
        var saw = false;
        var stable = 0;
        string? lastJson = null;
        var snap = PageSnap.Blank("") with { Model = "deepseek" };

        string? JsonOnPage()
        {
            var found = ClaudeReply.ParseJson(snap.Assistant, job.Prompt);
            return found != null && ClaudeReply.Parses(found) && (found != stale || snap.Fresh) ? found : null;
        }

        while (Now() < deadline)
        {
            if (_cancelled.Contains(job.RequestId))
            {
                await Quietly(tab.RunAsync("globalThis.__afDeepSeek && globalThis.__afDeepSeek.clickStop()", userGesture: true));
                return ChatResult.Cancelled;
            }
            snap = await SnapAsync(tab);
            if (snap.Challenge) return ChatResult.Fail("challenge", Challenge);
            if (snap.SignedOut) return ChatResult.Fail("signed_out", "DeepSeek Chat signed out while writing. Sign in again from the sidebar.");
            var body = ClaudeReply.Body(snap.Assistant, job.Prompt);
            if (snap.Stop || (body.Length > 0 ? body : ClaudeReply.Flat(snap.Assistant)) is { Length: >= 24 } text && text != prior) saw = true;
            var json = JsonOnPage();
            stable = json != null && json == lastJson ? stable + 1 : 0;
            lastJson = json;
            if (json != null && stable >= (snap.Stop ? 1 : 2)) return ChatResult.Answer(json, "deepseek");
            if (snap.PromptTooLong && json is null) return ChatResult.Fail("input", "DeepSeek Chat rejected the prompt because it is too long.");
            if (snap.UsageLimited && json is null) return ChatResult.Fail("limit", "DeepSeek Chat is out of messages on this account. Wait, then try again.");
            await Task.Delay(700);
        }

        if (JsonOnPage() is { } late) return ChatResult.Answer(late, "deepseek");
        if (snap.PromptTooLong) return ChatResult.Fail("input", "DeepSeek Chat rejected the prompt because it is too long.");
        if (snap.UsageLimited) return ChatResult.Fail("limit", "DeepSeek Chat is out of messages on this account. Wait, then try again.");
        return ChatResult.Fail("timeout", saw
            ? "DeepSeek finished on screen but ApplyFlow could not read the JSON. Try Tailor again."
            : "DeepSeek did not start a reply.");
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
        await Quietly(tab.RunAsync("globalThis.__afDeepSeek && globalThis.__afDeepSeek.clickStop()", userGesture: true));
    }

    private string? FindSlot(string key) =>
        _slots.TryGetValue(key, out var slot) && Now() - slot.At <= 30 * 60_000 ? slot.Url : null;

    private void Remember(string key, string url)
    {
        if (DeepSeekSite.IsDeepSeekUrl(url) && url.Contains("/chat/", StringComparison.OrdinalIgnoreCase))
            _slots[key] = (url, Now());
    }
}
