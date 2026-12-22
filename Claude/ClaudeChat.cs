using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Claude;

internal sealed record ClaudeStatus(string State, string Detail, string? CheckedAt);

/// <summary>What the screens get back. chatResume.ts in the renderer decides by <see cref="Code"/> whether to try again.</summary>
internal sealed record ChatResult(
    bool Ok,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null)
{
    public bool Renamed => false;
    public static ChatResult Answer(string text, string model) => new(true, Text: text, Model: model);
    public static ChatResult Fail(string code, string detail) => new(false, Code: code, Detail: detail);
    public static ChatResult Cancelled => Fail("cancelled", "Cancelled.");
}

/// <summary>
/// Runs the chats on Claude.ai, one after another, and keeps track of the sign-in. Ported from electron/claude/claudeChat.ts.
/// Everything happens on the window's thread. Security checks are left to the person.
/// </summary>
internal sealed class ClaudeChat
{
    private const string Home = "https://claude.ai/";
    private const string NewChat = "https://claude.ai/new";
    private const string Login = "https://claude.ai/login";
    private const int ChallengeGraceMs = 20_000;
    private const int ChallengePauseMs = 15 * 60_000;
    /// <summary>How long a finished JSON reply may keep streaming before ApplyFlow presses Stop.</summary>
    private const int FinishWritingMs = 45_000;
    private const int OpenLimitMs = 60_000;
    private const string Challenge = "Claude.ai wants a quick security check. Click the Claude.ai indicator and finish it in the window that opens. ApplyFlow will not bypass it.";
    private const string ChallengeInWindow = "Claude.ai is running a security check. If it asks, confirm you’re human in the sign-in window. ApplyFlow will not bypass it.";
    private const string SignIn = "Finish signing in to Claude.ai. ApplyFlow will not complete a CAPTCHA or security check for you.";
    private const string SwitchAccount = "This Claude.ai account is still signed in. Log out of it in this window, then sign in with the other account. ApplyFlow will leave the window open.";
    private const string SignedOut = "Signed out of Claude.ai. Click the indicator to sign in again.";
    private const string ChallengeLoop = "Claude.ai’s security check keeps coming back, so it may not accept this browser on this network. ApplyFlow stopped reloading it. Try again later or from another network, or switch resume generation to the Claude API in Settings.";
    private const string LoginChecks = "login";

    private readonly Action<ClaudeStatus> _emit;
    private readonly Func<Task<IClaudeBrowser>> _openBrowser;
    private readonly Diagnostics _diagnostics;
    private readonly Action<Action>? _onChallengeLoop;
    private readonly string _pageApi;
    private readonly TimeProvider _time;
    private readonly HashSet<string> _cancelled = [];
    private readonly LoopDetector _loginChecks;
    /// <summary>One Claude.ai chat per research title and one per resume title. Retries continue in the same chat.</summary>
    private readonly ChatSlots _slots;
    private IClaudeBrowser? _browser;
    private Task<IClaudeBrowser>? _launching;
    private ClaudeTabGuard? _worker;
    private IClaudeTab? _login;
    private IClaudeTab? _loopReported;
    private bool _loginStarting;
    /// <summary>Set after Sign out, so the hidden tab is not sent to the login page (that page opens windows we then close).</summary>
    private bool _userSignedOut;
    private bool _disposed;
    private bool _composerDirty;
    private long? _lastLoad;
    private long? _challengeAt;
    private Task _tail = Task.CompletedTask;
    /// <summary>The last step a job reached, so a failure says where it stopped.</summary>
    private string _jobStep = "";

    /// <param name="pageApi">The script in Assets/claude-page.js that reads and fills the page.</param>
    /// <param name="onChallengeLoop">Told when Claude.ai keeps showing its check. The argument closes the sign-in window.</param>
    public ClaudeChat(Action<ClaudeStatus> emit, Func<Task<IClaudeBrowser>> openBrowser, Diagnostics diagnostics, string pageApi, Action<Action>? onChallengeLoop = null, TimeProvider? time = null)
    {
        _emit = emit;
        _openBrowser = openBrowser;
        _diagnostics = diagnostics;
        _pageApi = pageApi;
        _onChallengeLoop = onChallengeLoop;
        _time = time ?? TimeProvider.System;
        _loginChecks = new LoopDetector(ChallengePolicy.LoopWindowMs, Now);
        _slots = new ChatSlots(Now);
    }

    public ClaudeStatus Status { get; private set; } = new("checking", "Checking Claude.ai…", null);

    public Task<object?> ReportAsync() => _browser?.ReportAsync() ?? Task.FromResult<object?>(null);

    /// <summary>Checks the session a moment after the app started and then every 90 seconds.</summary>
    public async Task RunChecksAsync()
    {
        await Delay(2_500);
        while (!_disposed)
        {
            ScheduleCheck();
            await Delay(90_000);
        }
    }

    public Task CloseAsync()
    {
        _disposed = true;
        return _browser?.CloseAsync() ?? Task.CompletedTask;
    }

    // ---- Small helpers ---------------------------------------------------------------------------------

    private long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();
    private string Stamp() => JsonUtil.Iso(_time.GetUtcNow().UtcDateTime);
    private Task Delay(int ms) => Task.Delay(TimeSpan.FromMilliseconds(ms), _time);

    private void Emit(string state, string detail, bool stamp = true)
    {
        Status = new ClaudeStatus(state, detail, stamp ? Stamp() : Status.CheckedAt);
        if (!_disposed) _emit(Status);
    }

    /// <summary>Jobs, checks and sign-out use the same hidden tab, so they run one at a time, in order.</summary>
    private async Task<T> Enqueue<T>(Func<Task<T>> work)
    {
        var before = _tail;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tail = done.Task;
        await before;
        try { return await work(); }
        finally { done.SetResult(); }
    }

    private Task Enqueue(Func<Task> work) => Enqueue(async () =>
    {
        await work();
        return true;
    });

    private static async Task<bool> Quietly(Task work)
    {
        try
        {
            await work;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private string Partition => _browser?.Partition ?? "persist:applyflow-claude";
    private bool LoginOpen => _loginStarting || _login is { IsClosed: false };

    private static string RedactChat(string url) => Regex.Replace(url, "/chat/[0-9a-f-]{36}", "/chat/…", RegexOptions.IgnoreCase);

    // ---- The browser and its hidden tab ----------------------------------------------------------------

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
            // Returns first, so _launching is set before this method can clear it.
            await Task.Yield();
            var browser = await _openBrowser();
            if (_disposed)
            {
                await browser.CloseAsync();
                throw new InvalidOperationException("ApplyFlow is closing.");
            }
            _browser = browser;
            _worker = null;
            browser.MainResponse += OnMainResponse;
            return browser;
        }
        finally
        {
            _launching = null;
        }
    }

    private void OnMainResponse(ClaudeResponse r)
    {
        if (_login is not { IsClosed: false } tab || r.TabId != tab.Id) return;
        if (!r.Challenge)
        {
            if (r.Status is >= 200 and < 300) _loginChecks.Reset(LoginChecks);
            return;
        }
        if (_loginChecks.Note(LoginChecks) >= ChallengePolicy.LoopCount)
            CheckNotAccepted(tab, r.Url, $"Security check shown {ChallengePolicy.LoopCount} times within {ChallengePolicy.LoopWindowMs / 60_000} minutes");
    }

    private void CheckNotAccepted(IClaudeTab tab, string url, string detail)
    {
        if (_loopReported == tab || tab.IsClosed) return;
        _loopReported = tab;
        _diagnostics.Record(Partition, "claude sign-in", "challenge-loop", url, detail);
        Emit("error", ChallengeLoop);
        _onChallengeLoop?.Invoke(tab.Close);
    }

    private async Task<ClaudeTabGuard> EnsureWorkerAsync()
    {
        var browser = await GetBrowserAsync();
        if (_worker is { IsClosed: false } open) return open;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var tab = await ClaudeTabGuard.Limit(browser.OpenWorkerAsync(), OpenLimitMs, "Claude.ai could not open its background tab.", _time);
                return _worker = new ClaudeTabGuard(tab, _time);
            }
            catch (Exception) when (attempt == 0)
            {
                await Delay(2_000);
            }
        }
    }

    /// <summary>A page that stopped answering scripts is closed, so the next job or retry gets a fresh tab.</summary>
    private void RecycleWorker()
    {
        var stuck = _worker;
        _worker = null;
        _lastLoad = null;
        _composerDirty = false;
        if (stuck is { IsClosed: false }) stuck.Close();
    }

    private async Task ParkWorkerAsync()
    {
        if (_worker is { IsClosed: false } tab) await Quietly(tab.LoadAsync("about:blank", 5_000));
    }

    private async Task StepAsideAsync()
    {
        _lastLoad = null;
        if (_worker is { IsClosed: false } tab && ClaudeSite.IsClaudeUrl(tab.Url)) await ParkWorkerAsync();
    }

    /// <summary>
    /// Opens a claude.ai page. Its load event waits for every resource, so it can come minutes after the page is usable. A late
    /// load is no failure while the tab is on that page: the caller then waits for the message box itself.
    /// </summary>
    private async Task OpenPageAsync(ClaudeTabGuard tab, string url, int timeoutMs)
    {
        if (!ClaudeSite.SamePath(tab.Url, url)) await Quietly(tab.PrepareForNavigationAsync());
        try
        {
            await tab.LoadAsync(url, timeoutMs);
        }
        catch (Exception e) when (e is not StuckException && !tab.OnChallengePage)
        {
            var at = tab.Url;
            // Only when the tab really reached that page. A navigation that never happened leaves it on the previous chat, and
            // a prompt sent there would land in the wrong conversation.
            var arrived = url == Home ? ClaudeSite.IsClaudeUrl(at) : ClaudeSite.SamePath(at, url);
            if (!arrived)
            {
                if (!e.Message.Contains("time limit", StringComparison.OrdinalIgnoreCase)) throw;
                // Trying again in this tab fails the same way, so the caller gets a fresh one.
                _diagnostics.Record(Partition, "claude chat", "navigation-error", RedactChat(at),
                    $"Opening {RedactChat(url)} timed out; the tab stayed on {(at.Length == 0 ? "a blank page" : RedactChat(at))}, so it will be replaced");
                throw new StuckException(e.Message);
            }
            _diagnostics.Record(Partition, "claude chat", "navigation-error", RedactChat(at), $"Page load event late ({e.Message}); continuing because the tab is on claude.ai");
        }
    }

    // ---- Reading the page ------------------------------------------------------------------------------

    private async Task EnsureApiAsync(IClaudeTab tab)
    {
        const string probe = "typeof globalThis.__afClaude===\"object\"&&typeof globalThis.__afClaude.snapshot===\"function\"&&typeof globalThis.__afClaude.selectModel===\"function\"";
        var ready = false;
        try { ready = (await tab.RunAsync(probe)).AsBool() == true; }
        catch (Exception) { /* a new page; the script is installed below */ }
        if (!ready) await tab.RunAsync(_pageApi);
    }

    private async Task<PageSnap> SnapAsync(IClaudeTab tab)
    {
        var href = tab.Url;
        if (tab.OnChallengePage) return PageSnap.Blank(href) with { Challenge = true };
        if (!ClaudeSite.IsClaudeUrl(href)) return PageSnap.Blank(href);
        try
        {
            await EnsureApiAsync(tab);
            return PageSnap.From(await tab.RunAsync("globalThis.__afClaude.snapshot()"), href);
        }
        catch (Exception e) when (e is not StuckException)
        {
            return PageSnap.Blank(href);
        }
    }

    private async Task<PageSnap> ReadAuthAsync(IClaudeTab tab, int budgetMs, int challengeGraceMs = 0)
    {
        var start = Now();
        while (true)
        {
            var snap = await SnapAsync(tab);
            if (snap.SignedOut || (snap.Composer && ClaudeSite.IsClaudeUrl(snap.Href))) return snap;
            if (Now() - start >= (snap.Challenge ? challengeGraceMs : budgetMs)) return snap;
            await Delay(400);
        }
    }

    /// <summary>
    /// The conversation as Claude.ai's page loads it: the reply exactly as written and the prompt it answers. Changes to the
    /// page layout and an earlier answer in a reused chat do not matter there.
    /// </summary>
    private async Task<ApiReply> ReadApiAsync(IClaudeTab tab)
    {
        try
        {
            await EnsureApiAsync(tab);
            if (await tab.RunAsync("globalThis.__afClaude.readReply ? globalThis.__afClaude.readReply() : null") is not JsonObject r) return ApiReply.Unread("page helper missing");
            return r["ok"].AsBool() != true
                ? ApiReply.Unread(r["why"].AsString() ?? "unreadable")
                : new ApiReply(true, r["prompt"].AsString() ?? "", r["text"].AsString() ?? "", r["done"].AsBool() == true, "");
        }
        catch (Exception e)
        {
            return ApiReply.Unread(e.Message[..Math.Min(160, e.Message.Length)]);
        }
    }

    // ---- The session -----------------------------------------------------------------------------------

    private void ScheduleCheck() => _ = Enqueue(CheckStatusAsync);

    private async Task CheckStatusAsync()
    {
        if (_disposed || LoginOpen) return;
        // A signed-out Claude.ai page opens account choosers. Those windows belong to the hidden tab, so ApplyFlow closes them
        // as soon as they appear and the person never gets to sign in. It stays signed out until they use the sign-in window.
        if (_userSignedOut || Status.State == "signed_out") return;
        if (_challengeAt is { } at && Now() - at < ChallengePauseMs) return;
        var showWait = Status.State != "ready";
        if (showWait) Emit("checking", "Checking Claude.ai…", stamp: false);
        try
        {
            var tab = await EnsureWorkerAsync();
            if (!ClaudeSite.IsClaudeUrl(tab.Url) || _lastLoad is not { } loaded || Now() - loaded > 10 * 60_000)
            {
                if (showWait) Emit("connecting", "Opening Claude.ai…", stamp: false);
                await OpenPageAsync(tab, Home, 45_000);
                _lastLoad = Now();
            }
            var snap = await ReadAuthAsync(tab, 12_000, ChallengeGraceMs);
            if (snap.Challenge)
            {
                await NeedUserAsync();
                return;
            }
            _challengeAt = null;
            if (snap.Composer && !snap.SignedOut && ClaudeSite.IsClaudeUrl(snap.Href))
            {
                Emit("ready", "Connected");
            }
            else if (snap.SignedOut)
            {
                await HoldSignedOutAsync();
                Emit("signed_out", "Signed out. Click to sign in to Claude.ai.");
            }
            else
            {
                Emit("error", "Could not confirm the Claude.ai session. Click the indicator to sign in.");
            }
        }
        catch (Exception e)
        {
            // A page held on Cloudflare's check never finishes loading. Say so instead of "time limit".
            if (_worker is { OnChallengePage: true })
            {
                await NeedUserAsync();
                return;
            }
            if (e is StuckException) RecycleWorker();
            Emit("error", e.Message);
        }
    }

    private async Task NeedUserAsync()
    {
        _challengeAt = Now();
        await StepAsideAsync();
        Emit("error", Challenge);
    }

    /// <summary>Parks the hidden tab off the login page so it stops opening account windows.</summary>
    private async Task HoldSignedOutAsync()
    {
        _userSignedOut = true;
        if (_worker is not { IsClosed: false } tab || !PageSnap.OnSignInPage(tab.Url)) return;
        await ParkWorkerAsync();
        _lastLoad = Now();
    }

    public void OpenLogin()
    {
        if (_disposed || _loginStarting) return;
        if (_login is { IsClosed: false } open)
        {
            open.Focus();
            return;
        }
        var switching = _userSignedOut || Status.State == "signed_out";
        var closeWhenReady = switching || Status.State != "ready";
        _challengeAt = null;
        _loginStarting = true;
        Emit("connecting", SignIn, stamp: false);
        _loginChecks.Reset(LoginChecks);
        _ = Enqueue(StepAsideAsync);
        _ = StartLoginAsync(switching, closeWhenReady);
    }

    private async Task StartLoginAsync(bool switching, bool closeWhenReady)
    {
        try
        {
            var browser = await GetBrowserAsync();
            var tab = await browser.OpenLoginAsync(switching ? Login : NewChat);
            if (_disposed)
            {
                tab.Close();
                return;
            }
            _loginStarting = false;
            if (!tab.IsClosed)
            {
                _login = tab;
                _ = WatchLoginAsync(tab, closeWhenReady, switching);
            }
            tab.OnClosed(() =>
            {
                if (_login == tab) _login = null;
                if (_disposed) return;
                // Closed without signing in: the status must not stay on "Finish signing in".
                if (_userSignedOut && Status.State != "ready") Emit("signed_out", SignedOut);
                ScheduleCheck();
            });
        }
        catch (Exception e)
        {
            Emit("error", $"Could not open the Claude.ai sign-in window: {e.Message}");
        }
        finally
        {
            _loginStarting = false;
        }
    }

    private async Task WatchLoginAsync(IClaudeTab tab, bool closeWhenReady, bool switching)
    {
        long? challengeSince = null;
        var sawSignedOut = false;
        var promptedLogin = false;
        while (!_disposed && !tab.IsClosed)
        {
            PageSnap? page = null;
            try { page = await ReadAuthAsync(tab, 4_000); }
            catch (Exception) { /* between two pages */ }
            if (_disposed || tab.IsClosed) return;
            if (page != null && (page.SignedOut || PageSnap.OnSignInPage(page.Href))) sawSignedOut = true;
            var signedIn = page is { SignedIn: true };
            // A page still showing the account that was just signed out is no new sign-in. Closing here made the window open and
            // shut before the other account could be used.
            if (signedIn && switching && !sawSignedOut)
            {
                if (!promptedLogin)
                {
                    promptedLogin = true;
                    await Quietly(tab.LoadAsync(Login, 20_000));
                    if (_disposed || tab.IsClosed) return;
                }
                Emit("connecting", SwitchAccount, stamp: false);
                await Delay(1_500);
                continue;
            }
            if (signedIn)
            {
                if (closeWhenReady)
                {
                    await Delay(900);
                    if (_disposed || tab.IsClosed) return;
                    var again = await SnapAsync(tab);
                    if (!again.SignedIn)
                    {
                        if (again.SignedOut || PageSnap.OnSignInPage(again.Href)) sawSignedOut = true;
                        continue;
                    }
                }
                _userSignedOut = false;
                _challengeAt = null;
                Emit("ready", "Connected");
                if (closeWhenReady) tab.Close();
                return;
            }
            if (page is { Challenge: true })
            {
                challengeSince ??= Now();
                if (Now() - challengeSince >= ChallengePolicy.StuckMs) CheckNotAccepted(tab, tab.Url, $"Security check still showing after {ChallengePolicy.StuckMs / 1000} s");
            }
            else
            {
                challengeSince = null;
            }
            if (_loopReported != tab) Emit("connecting", page is { Challenge: true } ? ChallengeInWindow : SignIn, stamp: false);
            else if (Status.Detail != ChallengeLoop) Emit("error", ChallengeLoop);
            await Delay(1_500);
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
            Emit("checking", "Signing out of Claude.ai…", stamp: false);
            try { await (await GetBrowserAsync()).ResetAsync(); }
            catch (Exception e) { _diagnostics.Record(Partition, "settings", "session-reset", detail: $"Not completed: {e.Message}"); }
            _challengeAt = null;
            _slots.Clear();
            // The hidden tab is left blank. Loading the login page there opens account windows, and ApplyFlow closes every window
            // that tab opens, so the sign-in window flashes and a different account cannot sign in.
            await StepAsideAsync();
            RecycleWorker();
            Emit("signed_out", SignedOut);
        });
    }

    // ---- Jobs ------------------------------------------------------------------------------------------

    public void Cancel(string requestId)
    {
        if (requestId.Length == 0) return;
        _cancelled.Add(requestId);
        if (_worker is { IsClosed: false, OnChallengePage: false } tab && ClaudeSite.IsClaudeUrl(tab.Url)) _ = Quietly(PressStopAsync(tab));
    }

    private static Task<JsonNode?> PressStopAsync(IClaudeTab tab) => tab.RunAsync("globalThis.__afClaude && globalThis.__afClaude.clickStop()", userGesture: true);

    public Task<ChatResult> CompleteAsync(JsonObject req) => Enqueue(async () =>
    {
        _jobStep = "Checking the Claude.ai session";
        var job = ChatJob.From(req);
        try
        {
            var result = await RunJobAsync(job);
            if (!result.Ok && result.Code != "cancelled")
                _diagnostics.Record(Partition, "claude chat", "chat-failed", _worker is { IsClosed: false } tab ? RedactChat(tab.Url) : null, $"{_jobStep} → {result.Code}: {result.Detail}");
            return result;
        }
        finally
        {
            _cancelled.Remove(job.RequestId);
        }
    });

    private async Task<ChatResult> RunJobAsync(ChatJob job)
    {
        if (string.IsNullOrWhiteSpace(job.Prompt)) return ChatResult.Fail("input", "The prompt was empty.");
        if (_cancelled.Contains(job.RequestId)) return ChatResult.Cancelled;
        if (LoginOpen && Status.State != "ready") return ChatResult.Fail("signed_out", "Finish signing in to Claude.ai in the sign-in window, then try again.");
        if (Status.State != "ready") await CheckStatusAsync();
        if (_cancelled.Contains(job.RequestId)) return ChatResult.Cancelled;
        if (Status.State != "ready") return SessionNotReady();
        Step($"Opening Claude.ai for {job.Words.Subject}…");
        try
        {
            var tab = await EnsureWorkerAsync();
            var reused = await OpenChatAsync(tab, job);
            if (_cancelled.Contains(job.RequestId)) return ChatResult.Cancelled;
            _jobStep = $"Waiting for the Claude.ai message box ({RedactChat(tab.Url)})";
            if (await WaitForComposerAsync(tab, job.RequestId) is { } blocked) return await SettleFailureAsync(blocked);
            await EnsureApiAsync(tab);
            if (await SendAsync(tab, job, reused) is { } notSent) return await SettleFailureAsync(notSent);

            Step($"Waiting for {job.Words.Answer} from Claude.ai…");
            var before = (await SnapAsync(tab)).Assistant;
            var reply = await WaitForReplyAsync(tab, job, before, reused);
            _slots.Remember(job.SlotKey, tab.Url);
            _composerDirty = false;
            if (!reply.Ok)
            {
                if (reply.Code is not ("cancelled" or "challenge")) await FinishWritingAsync(tab, 0);
                return await SettleFailureAsync(reply);
            }
            _challengeAt = null;
            // A short JSON reply (job titles) can be read while Claude.ai is still writing. Leaving a chat in the middle of a reply
            // trips its "leave site?" guard, and the next job's page then never opens. The same goes for a rename still running.
            await FinishWritingAsync(tab, FinishWritingMs);
            await RenameChatAsync(tab, job.Title);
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
                // "input" is tried again by the caller, which then starts in a fresh tab.
                return ChatResult.Fail("input", $"{e.Message} ApplyFlow is retrying in a fresh Claude.ai tab.");
            }
            Emit("error", e.Message);
            return ChatResult.Fail(e.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ? "timeout" : "input", e.Message);
        }
    }

    private void Step(string detail)
    {
        _jobStep = detail.TrimEnd('…');
        Emit("ready", detail);
    }

    private ChatResult SessionNotReady() => Status.State switch
    {
        "signed_out" => ChatResult.Fail("signed_out", Status.Detail),
        // A page that did not load or answer is worth another try. Only a security check needs the person.
        "error" when Status.Detail != Challenge => ChatResult.Fail("input", $"Claude.ai didn’t respond: {Status.Detail}"),
        _ => ChatResult.Fail("challenge", Status.Detail),
    };

    /// <summary>Opens this job's chat, or a new one. Returns true for a chat that already has an answer in it.</summary>
    private async Task<bool> OpenChatAsync(ClaudeTabGuard tab, ChatJob job)
    {
        var saved = tab.OnChallengePage ? null : _slots.Find(job.SlotKey);
        if (saved != null)
        {
            Step($"Continuing {job.Words.Subject} chat on Claude.ai…");
            if (tab.Url != saved) await OpenPageAsync(tab, saved, 30_000);
        }
        // Research may start in the empty chat the session check opened.
        else if (tab.OnChallengePage || job.Kind != ChatKind.Research || !ClaudeSite.SamePath(tab.Url, NewChat) || _composerDirty)
        {
            Step("Starting a new Claude.ai chat…");
            await OpenPageAsync(tab, NewChat, 25_000);
        }
        _lastLoad = Now();
        _composerDirty = false;
        return saved != null;
    }

    private async Task<ChatResult?> WaitForComposerAsync(IClaudeTab tab, string requestId)
    {
        var deadline = Now() + 45_000;
        var signedOutPolls = 0;
        long? challengeSince = null;
        while (Now() < deadline)
        {
            if (_cancelled.Contains(requestId)) return ChatResult.Cancelled;
            var snap = await SnapAsync(tab);
            if (snap.Challenge)
            {
                challengeSince ??= Now();
                if (Now() - challengeSince >= ChallengeGraceMs || LoginOpen) return ChatResult.Fail("challenge", Challenge);
                await Delay(500);
                continue;
            }
            challengeSince = null;
            if (snap.UsageLimited) return ChatResult.Fail("limit", "Claude.ai reported a usage limit on this account.");
            if (snap.Composer && !snap.SignedOut && ClaudeSite.IsClaudeUrl(snap.Href)) return null;
            if (snap.SignedOut && ++signedOutPolls >= 3) return ChatResult.Fail("signed_out", "Claude.ai is signed out. Sign in from the sidebar indicator.");
            await Delay(400);
        }
        return ChatResult.Fail("input", "Claude.ai did not show the message box. Sign in from the sidebar indicator and try again.");
    }

    /// <summary>Selects the model, writes the prompt and presses Send. Returns the reason when one of them did not work.</summary>
    private async Task<ChatResult?> SendAsync(IClaudeTab tab, ChatJob job, bool reused)
    {
        if (!reused && job.Model is { } model)
        {
            Step("Selecting the model from Settings…");
            _jobStep = "Selecting the Claude.ai model from Settings";
            var selected = await tab.RunAsync($"globalThis.__afModel = {JsonUtil.Stringify(model)}; globalThis.__afClaude.selectModel()", userGesture: true) as JsonObject;
            if (selected?["ok"].AsBool() != true) return ChatResult.Fail("input", model.NotSelected(selected?["reason"].AsString()));
        }
        _composerDirty = true;
        Step($"Sending {job.Words.Request} to Claude.ai…");
        var inserted = await tab.RunAsync($"globalThis.__afPrompt = {JsonUtil.Stringify(job.Prompt)}; globalThis.__afClaude.insert()", userGesture: true);
        if (inserted.AsBool() != true) return ChatResult.Fail("input", "Claude.ai did not accept the prompt in the message box.");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0) await Delay(600);
            if ((await tab.RunAsync("globalThis.__afClaude.clickSend()", userGesture: true)).AsBool() == true) return null;
        }
        return ChatResult.Fail("input", "Claude.ai did not enable Send. Sign in again from the sidebar if the session expired.");
    }

    private async Task<ChatResult> WaitForReplyAsync(IClaudeTab tab, ChatJob job, string before, bool reused)
    {
        var deadline = Now() + job.TimeoutMs;
        // In a reused chat the previous answer is still on screen. Its JSON only counts as the new reply once the page shows an
        // answer after the newest prompt: Claude.ai often repeats the same research word for word.
        var stale = reused ? ClaudeReply.ParseJson(before, job.Prompt) : null;
        var prior = ClaudeReply.Flat(before);
        var saw = false;
        var stable = 0;
        var doneWithoutJson = 0;
        string? lastJson = null;
        var snap = PageSnap.Blank("");
        var api = ApiReply.Unread("not read yet");

        string? JsonOnPage()
        {
            var found = ClaudeReply.ParseJson(snap.Assistant, job.Prompt);
            return found != null && ClaudeReply.Parses(found) && (found != stale || snap.Fresh) ? found : null;
        }

        for (var poll = 0; Now() < deadline; poll++)
        {
            if (_cancelled.Contains(job.RequestId))
            {
                await Quietly(PressStopAsync(tab));
                return ChatResult.Cancelled;
            }
            snap = await SnapAsync(tab);
            if (snap.Challenge) return ChatResult.Fail("challenge", Challenge);
            if (snap.SignedOut) return ChatResult.Fail("signed_out", "Claude.ai signed out while writing. Sign in again from the sidebar.");
            if (snap.UsageLimited) return ChatResult.Fail("limit", "Claude.ai reported a usage limit on this account.");
            var body = ClaudeReply.Body(snap.Assistant, job.Prompt);
            if (snap.Stop || (body.Length > 0 ? body : ClaudeReply.Flat(snap.Assistant)) is { Length: >= 24 } text && text != prior) saw = true;

            if (poll % 3 == 0)
            {
                api = await ReadApiAsync(tab);
                if (api.Ok && api.Text.Length > 0 && (!reused || api.Answers(job.Prompt)))
                {
                    saw = true;
                    if (ClaudeReply.ParseJson(api.Text, "") is { } written && ClaudeReply.Parses(written)) return ChatResult.Answer(written, snap.Model);
                    doneWithoutJson = api.Done ? doneWithoutJson + 1 : 0;
                    if (doneWithoutJson >= 2)
                    {
                        var said = ClaudeReply.Flat(api.Text);
                        return ChatResult.Fail("input", $"Claude.ai answered without the JSON ApplyFlow asked for: “{(said.Length > 160 ? said[..160] + "…" : said)}”");
                    }
                }
            }

            var json = JsonOnPage();
            stable = json != null && json == lastJson ? stable + 1 : 0;
            lastJson = json;
            // The same complete JSON several times in a row, so it is not a part of a longer one still being written.
            if (json != null && stable >= (snap.Stop ? 1 : 2)) return ChatResult.Answer(json, snap.Model);
            await Delay(700);
        }

        if (JsonOnPage() is { } late) return ChatResult.Answer(late, snap.Model);
        if (saw && snap.Stop && snap.Assistant.Contains('{'))
            return ChatResult.Fail("input", "Claude.ai stopped but the resume JSON looks incomplete. Wait until the reply fully finishes on Claude.ai, then try Tailor again.");
        var conversation = api.Ok ? $"{api.Text.Length} chars, done={api.Done}, samePrompt={api.Answers(job.Prompt)}" : api.Why;
        _diagnostics.Record(Partition, "claude chat", "reply-unread", RedactChat(tab.Url),
            $"reused={reused} page: {snap.Assistant.Length} chars, newReply={snap.Fresh}, starts “{ClaudeReply.Flat(snap.Assistant[..Math.Min(60, snap.Assistant.Length)])}” · conversation: {conversation}");
        return ChatResult.Fail("timeout", saw
            ? "Claude.ai finished on screen but ApplyFlow could not read the JSON. Copy the reply into a new chat or try again."
            : "Claude.ai did not start a reply.");
    }

    /// <summary>Waits for Claude.ai to stop writing, then presses Stop, so the tab can leave this chat.</summary>
    private async Task FinishWritingAsync(IClaudeTab tab, int maxMs)
    {
        var deadline = Now() + maxMs;
        try
        {
            while (true)
            {
                var snap = await SnapAsync(tab);
                if (!snap.Stop || snap.Challenge) return;
                if (Now() >= deadline) break;
                await Delay(700);
            }
            await PressStopAsync(tab);
            await Delay(800);
        }
        catch (StuckException) { RecycleWorker(); }
        catch (Exception) { /* the page is gone; the next job opens its own */ }
    }

    private async Task RenameChatAsync(IClaudeTab tab, string title)
    {
        var deadline = Now() + 8_000;
        while (Now() < deadline)
        {
            try
            {
                if (ClaudeSite.IsClaudeUrl(tab.Url) && !tab.OnChallengePage)
                {
                    await EnsureApiAsync(tab);
                    if ((await tab.RunAsync($"globalThis.__afTitle = {JsonUtil.Stringify(title)}; globalThis.__afClaude.rename()", userGesture: true)).AsBool() == true) return;
                }
            }
            catch (Exception) { /* a chat without a title works too */ }
            await Delay(700);
        }
    }

    private async Task<ChatResult> SettleFailureAsync(ChatResult result)
    {
        if (result.Code == "challenge")
        {
            await NeedUserAsync();
        }
        else if (result.Code == "signed_out")
        {
            await HoldSignedOutAsync();
            Emit("signed_out", result.Detail!);
        }
        else
        {
            ScheduleCheck();
        }
        return result;
    }
}
