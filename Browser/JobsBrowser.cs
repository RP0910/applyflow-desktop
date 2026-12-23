using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using ApplyFlow.Desktop.Host;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ApplyFlow.Desktop.Browser;

/// <summary>
/// The built-in browser: the Jobs tab, where ApplyFlow reads and fills pages, and plain web tabs.
/// Ported from browserTabs.ts, browserSession.ts and the jobs parts of electron/main.ts. Window thread only.
/// </summary>
internal sealed class JobsBrowser
{
    public const string Partition = "persist:dice";
    private static readonly HashSet<string> ReadOnly = ["AF_PING", "AF_GET_PAGE_STATE", "AF_EXTRACT_JOB", "AF_HIGHLIGHT_FIELD", "AF_SET_LAUNCHER", "AF_DIAGNOSE", "AF_CHECK_SUCCESS"];
    private static readonly HashSet<string> Slow = ["AF_UPLOAD_DOCUMENT", "AF_SUBMIT", "AF_OPEN_APPLICATION", "AF_SCAN_FIELDS", "AF_FILL_FIELDS", "AF_ANSWER_FIELD"];

    private readonly DiceInput _input;
    private readonly Diagnostics _diagnostics;
    private readonly Action<string, object?> _emit;
    private readonly Func<string?> _lastSearch;
    private readonly Action<string> _rememberSearch;
    private readonly Func<Window?> _owner;
    private readonly PageChannel _page;
    private readonly string _mainWorldScript;
    /// <summary>In the order they are shown. The Jobs tab is always first.</summary>
    private readonly List<Tab> _tabs = [];
    private readonly Tab _jobs;
    private readonly LoopDetector _challenges = new(ChallengePolicy.LoopWindowMs);
    private readonly Dictionary<int, TaskCompletionSource<JsonNode?>> _pending = [];
    private CoreWebView2Environment? _env;
    private ICdp? _cdp;
    private Tab _active;
    private int _nextId = 1;
    private int _nextRequest = 1;
    private bool _ready;
    private bool _visible = true;
    private bool _emitQueued;
    private bool _fitQueued;
    private System.Windows.Threading.DispatcherTimer? _fitTimer;
    private string? _firstUrl;
    private (List<string> Urls, List<int> Ids, int Active) _history = ([], [], -1);

    public JobsBrowser(WebView2 jobs, DiceInput input, Diagnostics diagnostics, Action<string, object?> emit, Func<string?> lastSearch, Action<string> rememberSearch, Func<Window?> owner)
    {
        _input = input;
        _diagnostics = diagnostics;
        _emit = emit;
        _lastSearch = lastSearch;
        _rememberSearch = rememberSearch;
        _owner = owner;
        _mainWorldScript = ReadAsset("main-world.js");
        _page = new PageChannel(ReadAsset("page-host.js"), ReadAsset("dice-page.js"));
        _page.Navigated += OnPageReplaced;
        _page.Message += OnPageMessage;
        _page.Request = (channel, req) => channel == "af:trusted" ? TrustedAsync(req) : throw new InvalidOperationException("Not allowed.");
        _jobs = _active = AddTab("jobs", jobs);
    }

    public async Task StartAsync(CoreWebView2Environment environment)
    {
        _env = environment;
        await _jobs.View.EnsureCoreWebView2Async(environment);
        var core = _jobs.View.CoreWebView2;
        Wire(_jobs, core);
        ScriptDialogs.Handle(core, _owner);
        core.NewWindowRequested += OnJobsNewWindow;
        _cdp = new WebViewCdp(core);
        await _input.AttachAsync(_cdp);
        await _page.StartAsync(_cdp);
        core.Navigate(_firstUrl ?? Paths.JobrightHome);
        QueueEmit();
    }

    // ---- State for the screens -------------------------------------------------------------------------

    public object BrowserState()
    {
        var core = _jobs.Core;
        var url = _jobs.Url;
        var search = Navigation.SearchIndex(_history.Urls, _history.Active);
        return new
        {
            url,
            title = _jobs.Title,
            searchUrl = _lastSearch() ?? (search >= 0 ? _history.Urls[search] : null),
            onSearch = Navigation.IsDiceSearchUrl(url),
            onApplication = Navigation.IsDiceApplicationUrl(url),
            canGoBack = core?.CanGoBack ?? false,
            canGoForward = core?.CanGoForward ?? false,
            loading = _jobs.Loading,
            ready = _ready,
        };
    }

    public object TabsState() => new
    {
        activeId = _active.Id,
        jobsId = _jobs.Id,
        tabs = _tabs.Select(t => new
        {
            id = t.Id,
            kind = t.Kind,
            title = t.Title,
            url = t.Url,
            loading = t.Loading,
            canGoBack = t.Core?.CanGoBack ?? false,
            canGoForward = t.Core?.CanGoForward ?? false,
            challenge = OnChallengePage(t),
            challengeLoop = t.ChallengeLoop,
            error = t.Error,
            crashed = t.Crashed,
        }).ToList(),
    };

    public async Task<object> DiagnosticsAsync(object? claudePartition)
    {
        var partitions = new List<object> { await StorageReportAsync(Partition, _jobs.Core) };
        if (claudePartition != null) partitions.Add(claudePartition);
        return new
        {
            electron = "not used (WebView2)",
            chromium = _env?.BrowserVersionString ?? "",
            userAgent = _jobs.Core?.Settings.UserAgent ?? "",
            partitions,
            events = _diagnostics.Events(),
        };
    }

    public static async Task<object> StorageReportAsync(string partition, CoreWebView2? core)
    {
        var cookies = core is null ? [] : await core.CookieManager.GetCookiesAsync(null);
        static string Site(CoreWebView2Cookie c) => c.Domain.TrimStart('.');
        return new
        {
            partition,
            persistent = true,
            cookies = cookies.Count,
            sites = cookies.Select(Site).Distinct().Count(),
            clearanceSites = cookies.Where(c => c.Name == "cf_clearance").Select(Site).Distinct().Order(StringComparer.Ordinal).ToArray(),
        };
    }

    // ---- The Jobs tab ----------------------------------------------------------------------------------

    public void NavigateJobs(string input)
    {
        Activate(_jobs.Id);
        LoadJobs(Navigation.NormalizeJobs(input));
    }

    private void LoadJobs(string url)
    {
        // The browser starts when its pane is first shown. Until then the address is kept, so the first page opened is the one asked for.
        if (_jobs.Core is { } core) core.Navigate(url);
        else _firstUrl = url;
    }

    public async Task BackAsync()
    {
        await ReadHistoryAsync();
        var target = Navigation.BackTargetIndex(_history.Urls, _history.Active);
        if (target >= 0 && target != _history.Active - 1) await GoToHistoryAsync(target);
        else if (_jobs.Core is { CanGoBack: true } core) core.GoBack();
    }

    public async Task BackToSearchAsync()
    {
        Activate(_jobs.Id);
        await ReadHistoryAsync();
        var (urls, _, active) = _history;
        var remembered = _lastSearch();
        var target = -1;
        if (remembered != null && urls.Count > 0) target = urls.LastIndexOf(remembered, Math.Clamp(active - 1, 0, urls.Count - 1));
        if (target < 0 || target >= active) target = Navigation.SearchIndex(urls, active);
        if (target >= 0) await GoToHistoryAsync(target);
        else LoadJobs(remembered ?? Paths.DiceSearchHome);
    }

    public void Forward() => _jobs.Core?.GoForward();
    public void ReloadJobs() => TabReload(_jobs.Id);
    public void ReloadActive() => TabReload(_active.Id);

    /// <summary>The page in front, for the Edit menu.</summary>
    public WebView2 ActiveView => _active.View;

    private async Task ReadHistoryAsync()
    {
        if (_cdp is null) return;
        try
        {
            var reply = await _cdp.Send("Page.getNavigationHistory");
            var entries = (reply["entries"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            _history = (entries.Select(e => e["url"].AsString() ?? "").ToList(), entries.Select(e => e["id"].AsInt()).ToList(), reply["currentIndex"].AsInt(-1));
        }
        catch (Exception) { /* the page is being replaced; the next navigation reads it again */ }
    }

    private Task GoToHistoryAsync(int index) => _cdp!.Send("Page.navigateToHistoryEntry", new JsonObject { ["entryId"] = _history.Ids[index] });

    public async Task ResetSessionAsync(string home)
    {
        if (_jobs.Core is { } core)
        {
            await core.Profile.ClearBrowsingDataAsync();
            foreach (var tab in _tabs) tab.Challenged = false;
            _diagnostics.Record(Partition, "settings", "session-reset");
        }
        foreach (var tab in _tabs.Where(t => t != _jobs).ToList()) CloseTab(tab.Id);
        Activate(_jobs.Id);
        LoadJobs(home);
    }

    // ---- Messages to and from the page -----------------------------------------------------------------

    public async Task<object?> SendAsync(JsonObject msg)
    {
        if (!_ready) throw new InvalidOperationException("Could not establish connection. Receiving end does not exist.");
        var type = msg["type"].AsString() ?? "";
        // Reading the page must not pull the person away from a web tab they are using. Only real work brings the Jobs tab forward.
        if (!ReadOnly.Contains(type))
        {
            if (OnChallengePage(_jobs)) throw new InvalidOperationException("The page is showing a security check. Complete it in the Jobs tab, then try again.");
            Activate(_jobs.Id);
        }
        var id = _nextRequest++;
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        try
        {
            await _page.Deliver("af:request", new JsonObject { ["id"] = id, ["msg"] = msg.DeepClone() });
            return await answer.Task.WaitAsync(TimeSpan.FromSeconds(Slow.Contains(type) ? 120 : 45));
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The Dice page did not answer in time.");
        }
        finally
        {
            _pending.Remove(id);
        }
    }

    private void OnPageMessage(string channel, JsonObject payload)
    {
        if (channel == "af:response")
        {
            if (!_pending.Remove(payload["id"].AsInt(), out var answer)) return;
            if (payload["error"].AsString() is { } error) answer.TrySetException(new InvalidOperationException(error));
            else answer.TrySetResult(payload["result"]?.DeepClone());
        }
        else if (channel == "af:event" && payload["type"].AsString() == "AF_READY")
        {
            _ready = true;
            EmitJobs();
        }
        else if (channel == "af:event")
        {
            _emit("dice:event", payload);
        }
    }

    private void OnPageReplaced(string url)
    {
        _ready = false;
        _rememberSearch(url);
        _ = _input.DisarmAllAsync();
        _ = RejectLaterAsync(_pending.Keys.ToList());
        EmitJobs();
    }

    /// <summary>A page that submits and moves on may still answer in its last moment, so its requests get a little time.</summary>
    private async Task RejectLaterAsync(List<int> open)
    {
        if (open.Count == 0) return;
        await Task.Delay(1500);
        Reject("Could not establish connection. The page changed.", open);
    }

    private void Reject(string reason, IEnumerable<int> ids)
    {
        foreach (var id in ids)
            if (_pending.Remove(id, out var answer)) answer.TrySetException(new InvalidOperationException(reason));
    }

    private async Task<object?> TrustedAsync(JsonObject req)
    {
        var url = _jobs.Core?.Source ?? "";
        if (_cdp is null || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Not a secure page.");
        switch (req["op"].AsString())
        {
            case "pageHelper":
                if (_mainWorldScript.Length == 0 || OnChallengePage(_jobs) || Navigation.IsSignInUrl(url)) return false;
                await _cdp.Evaluate(_mainWorldScript);
                return true;
            case "jobrightApply":
                var jobId = req["jobId"].AsString() ?? "";
                if (!Regex.IsMatch(jobId, "^[A-Za-z0-9_-]{4,80}$")) throw new InvalidOperationException("Not a Jobright job.");
                if (!Navigation.IsOnSite(url, "jobright.ai")) throw new InvalidOperationException("Open the Jobright job page to mark it as applied there.");
                return await _cdp.Evaluate(JobrightApplyScript(jobId), userGesture: true);
            default:
                if (Paths.IsDevelopment && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPLYFLOW_NO_TRUSTED"))) throw new InvalidOperationException("Real input is switched off.");
                return await _input.HandleAsync(req);
        }
    }

    /// <summary>Jobright's own "Yes, I applied" action, sent from its page so it uses that signed-in session.</summary>
    internal static string JobrightApplyScript(string jobId) => $$"""
        (async () => {
          const body = JSON.stringify({ jobId: {{JsonUtil.Stringify(jobId)}}, source: 0 });
          const urls = ['https://swan-api.jobright.ai/swan/job/apply', location.origin + '/swan/job/apply'];
          let last = { status: 0, json: null };
          for (const url of urls) {
            try {
              const res = await fetch(url, { method: 'POST', credentials: 'include', headers: { 'Content-Type': 'application/json', Accept: 'application/json' }, body });
              let json = null;
              try { json = await res.json(); } catch (e) {}
              last = { status: res.status, json };
              if (json && typeof json.success === 'boolean') return last;
              if (res.status === 401 || res.status === 403) return last;
            } catch (e) {}
          }
          return last;
        })()
        """;

    // ---- Tabs ------------------------------------------------------------------------------------------

    private Tab? Find(int id) => _tabs.FirstOrDefault(t => t.Id == id);

    private Tab AddTab(string kind, WebView2 view)
    {
        var tab = new Tab(_nextId++, kind, view);
        _tabs.Add(tab);
        return tab;
    }

    public int OpenTab(string? address, bool activate = true)
    {
        if (_env is null || _jobs.View.Parent is not System.Windows.Controls.Panel panel) return 0;
        var tab = AddTab("web", new WebView2 { Visibility = Visibility.Collapsed });
        tab.Url = (address is null ? null : Navigation.NormalizeAddress(address)) ?? "about:blank";
        tab.Loading = true;
        panel.Children.Add(tab.View);
        if (activate) _active = tab;
        ShowActive();
        QueueEmit();
        _ = StartTabAsync(tab, _env);
        return tab.Id;
    }

    private async Task StartTabAsync(Tab tab, CoreWebView2Environment environment)
    {
        try
        {
            await tab.View.EnsureCoreWebView2Async(environment);
            if (!_tabs.Contains(tab)) return;
            var core = tab.View.CoreWebView2;
            Wire(tab, core);
            core.NewWindowRequested += (_, e) => OnWebNewWindow(tab, core, e);
            core.Navigate(tab.Url);
        }
        catch (Exception e)
        {
            // Closed while it was starting, or the browser process is gone.
            tab.Loading = false;
            tab.Error = new PageError(0, e.Message, tab.Url);
        }
        QueueEmit();
    }

    public void CloseTab(int id)
    {
        if (Find(id) is not { } tab || tab == _jobs) return;
        var at = _tabs.IndexOf(tab);
        _tabs.Remove(tab);
        _challenges.Reset(tab.Id.ToString());
        tab.StuckCheck++;
        if (tab.View.Parent is System.Windows.Controls.Panel panel) panel.Children.Remove(tab.View);
        tab.View.Dispose();
        if (_active == tab) _active = _tabs[Math.Max(0, at - 1)];
        ShowActive();
        QueueEmit();
    }

    public void Activate(int id)
    {
        if (Find(id) is not { } tab || tab == _active) return;
        _active = tab;
        ShowActive();
        QueueEmit();
    }

    public void SetVisible(bool visible)
    {
        _visible = visible;
        ShowActive();
    }

    private void ShowActive()
    {
        foreach (var tab in _tabs) tab.View.Visibility = _visible && tab == _active ? Visibility.Visible : Visibility.Collapsed;
    }

    public void NavigateTab(int id, string input)
    {
        if (Find(id) is not { Kind: "web" } tab || Navigation.NormalizeAddress(input) is not { } url) return;
        if (tab.Core is { } core) core.Navigate(url);
        else tab.Url = url;
    }

    public void TabBack(int id) => Find(id)?.Core?.GoBack();
    public void TabForward(int id) => Find(id)?.Core?.GoForward();
    public void TabStop(int id) => Find(id)?.Core?.Stop();

    public void TabReload(int id)
    {
        if (Find(id) is not { } tab) return;
        tab.Error = null;
        tab.Crashed = false;
        tab.Core?.Reload();
        QueueEmit();
    }

    public void RetryCheck(int id)
    {
        if (Find(id) is not { } tab) return;
        ClearChallenge(tab);
        TabReload(id);
    }

    public bool OpenExternally(int id)
    {
        if (Find(id)?.Url is not { } url || !Navigation.IsWeb(url)) return false;
        Shell.Open(url);
        return true;
    }

    // ---- What every tab reports ------------------------------------------------------------------------

    private void Wire(Tab tab, CoreWebView2 core)
    {
        tab.Core = core;
        Restrict(core);
        string Source() => tab == _jobs ? "jobs tab" : $"tab {tab.Id}";
        void Changed()
        {
            QueueEmit();
            if (tab == _jobs) EmitJobs();
        }

        core.NavigationStarting += (_, e) =>
        {
            tab.Loading = true;
            tab.Error = null;
            tab.Crashed = false;
            tab.Requested = e.Uri;
            tab.Redirects = e.IsRedirected ? tab.Redirects + 1 : 0;
            if (tab.Redirects == 10) _diagnostics.Record(Partition, Source(), "redirect-loop", e.Uri, "10 redirects in one page load");
            Changed();
        };
        core.ContentLoading += (_, _) =>
        {
            if (tab.Reloads.Note(Navigation.RedactUrl(core.Source)) == 6)
                _diagnostics.Record(Partition, Source(), "navigation-loop", core.Source, "Opened 6 times within a minute");
        };
        core.SourceChanged += (_, _) =>
        {
            tab.Url = core.Source;
            // Jobright changes its address without loading a page, so this is where its searches are seen.
            if (tab == _jobs) _rememberSearch(tab.Url);
            Changed();
        };
        core.HistoryChanged += async (_, _) =>
        {
            if (tab == _jobs) await ReadHistoryAsync();
            Changed();
        };
        core.DocumentTitleChanged += (_, _) =>
        {
            tab.Title = core.DocumentTitle;
            Changed();
        };
        core.NavigationCompleted += (_, e) =>
        {
            tab.Loading = false;
            tab.Url = core.Source;
            tab.Title = core.DocumentTitle;
            // A 403 or 404 counts as "not successful" here, but the site did answer and its page is on screen (a security check
            // is such a page). Only a page that could not be loaded at all is an error.
            // Electron ignores ERR_ABORTED (-3): another load took over, or the pane was resized. WebView2 reports that as
            // OperationCanceled or ConnectionAborted. Showing it as "Couldn't open this page" makes a live page look crashed.
            if (!e.IsSuccess && e.HttpStatusCode < 400 && !IsAborted(e.WebErrorStatus))
            {
                var reason = Regex.Replace(e.WebErrorStatus.ToString(), "(?<=[a-z])(?=[A-Z])", " ");
                tab.Error = new PageError((int)e.WebErrorStatus, reason, tab.Requested);
                _diagnostics.Record(Partition, Source(), "navigation-error", tab.Requested, reason, code: (int)e.WebErrorStatus);
            }
            Changed();
            if (tab == _active) FitActive();
        };
        core.WebResourceResponseReceived += (_, e) =>
        {
            if (tab.Loading && WithoutFragment(e.Request.Uri) == WithoutFragment(tab.Requested)) OnMainResponse(tab, e);
        };
        core.ProcessFailed += (_, e) => OnProcessFailed(tab, core, e, Source());
    }

    /// <summary>The rules every page follows, pop-ups included.</summary>
    private void Restrict(CoreWebView2 core)
    {
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = Paths.IsDevelopment;
        core.Settings.IsZoomControlEnabled = false;
        // The app has its own shortcuts (F5, Ctrl+F, Ctrl+T, zoom). Copy, paste and undo still work.
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.PermissionRequested += (_, e) =>
        {
            var allowed = e.PermissionKind is CoreWebView2PermissionKind.MultipleAutomaticDownloads or CoreWebView2PermissionKind.Autoplay;
            e.State = allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            if (!allowed) _diagnostics.Record(Partition, "permissions", "permission-denied", core.Source, e.PermissionKind.ToString());
        };
        core.LaunchingExternalUriScheme += (_, e) =>
        {
            if (Regex.IsMatch(e.Uri, "^(mailto|tel):", RegexOptions.IgnoreCase)) return;
            e.Cancel = true;
            _diagnostics.Record(Partition, "permissions", "permission-denied", core.Source, "openExternal");
        };
    }

    private void OnProcessFailed(Tab tab, CoreWebView2 core, CoreWebView2ProcessFailedEventArgs e, string source)
    {
        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            _diagnostics.Record(Partition, source, "unresponsive", tab.Url);
            return;
        }
        if (e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.BrowserProcessExited)) return;
        _diagnostics.Record(Partition, source, "renderer-gone", tab.Url, $"{e.Reason} (exit code {e.ExitCode})");
        tab.Crashed = true;
        tab.Loading = false;
        if (tab == _jobs)
        {
            _ready = false;
            _ = _input.DisarmAllAsync();
            Reject("The Dice page stopped responding.", _pending.Keys.ToList());
            EmitJobs();
        }
        QueueEmit();
    }

    private static string WithoutFragment(string url) => url.Split('#', 2)[0];

    private static bool IsAborted(CoreWebView2WebErrorStatus status) =>
        status is CoreWebView2WebErrorStatus.OperationCanceled or CoreWebView2WebErrorStatus.ConnectionAborted;

    /// <summary>Shrink the page just enough that a wide layout, such as Jobright, fits the pane without a sideways scrollbar.</summary>
    public void FitActive()
    {
        if (_fitTimer is null)
        {
            _fitTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _fitTimer.Tick += async (_, _) =>
            {
                _fitTimer.Stop();
                if (_fitQueued) return;
                _fitQueued = true;
                try { await FitAsync(_active); }
                finally { _fitQueued = false; }
            };
        }
        _fitTimer.Stop();
        _fitTimer.Start();
    }

    private async Task FitAsync(Tab tab)
    {
        if (tab.Core is not { } core || tab.View.Visibility != Visibility.Visible || tab.View.ActualWidth < 40) return;
        try
        {
            // Measure at 100% so a wider pane can grow the page back up. Jobright reflows to the zoomed width,
            // so a measurement taken while already shrunk would keep the page small after the pane is dragged wider.
            if (Math.Abs(tab.View.ZoomFactor - 1) > 0.001) tab.View.ZoomFactor = 1;
            JsonNode? measure = null;
            double inner = 0, needed = 0;
            for (var wait = 0; wait < 8; wait++)
            {
                await Task.Delay(40);
                measure = JsonUtil.ParseNode(await core.ExecuteScriptAsync(NeededWidthScript));
                inner = measure?["inner"].AsNumber() ?? 0;
                needed = measure?["needed"].AsNumber() ?? 0;
                if (inner >= 40 && Math.Abs(inner - tab.View.ActualWidth) < 24) break;
            }
            if (inner < 40 || needed < 40) return;
            var next = needed > inner + 8 ? Math.Clamp(inner / needed, 0.5, 1) : 1;
            if (Math.Abs(next - tab.View.ZoomFactor) >= 0.01) tab.View.ZoomFactor = next;
        }
        catch (Exception)
        {
            // The page closed or navigated while it was being measured.
        }
    }

    private const string NeededWidthScript = """
        (() => {
          const root = document.documentElement;
          let needed = Math.max(root.scrollWidth, document.body ? document.body.scrollWidth : 0, window.innerWidth);
          for (const el of document.querySelectorAll('body *')) {
            const overflowX = getComputedStyle(el).overflowX;
            if ((overflowX === 'auto' || overflowX === 'scroll') && el.scrollWidth > needed) needed = el.scrollWidth;
          }
          return { inner: window.innerWidth, needed };
        })()
        """;

    // ---- Security checks -------------------------------------------------------------------------------

    /// <summary>ApplyFlow never answers a site's security check. It only notices one, to stay out of the way and to say so.</summary>
    private static bool OnChallengePage(Tab tab) => tab.Challenged || Navigation.IsChallengeTitle(tab.Title);

    private void OnMainResponse(Tab tab, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        var status = e.Response.StatusCode;
        var headers = e.Response.Headers;
        tab.Challenged = headers.Contains("cf-mitigated") && headers.GetHeader("cf-mitigated").Contains("challenge", StringComparison.OrdinalIgnoreCase);
        if (tab.Challenged)
        {
            _diagnostics.Record(Partition, "page", "challenge", e.Request.Uri, status: status);
            if (_challenges.Note(tab.Id.ToString()) >= ChallengePolicy.LoopCount)
                NotAccepted(tab, $"Security check shown {ChallengePolicy.LoopCount} times within {ChallengePolicy.LoopWindowMs / 60_000} minutes");
            _ = WatchStuckAsync(tab);
        }
        else
        {
            if (status >= 400) _diagnostics.Record(Partition, "page", "http-error", e.Request.Uri, status: status);
            if (status is >= 200 and < 300) ClearChallenge(tab);
        }
        QueueEmit();
    }

    private async Task WatchStuckAsync(Tab tab)
    {
        if (tab.WatchingStuck) return;
        tab.WatchingStuck = true;
        var check = tab.StuckCheck;
        await Task.Delay(ChallengePolicy.StuckMs);
        if (check != tab.StuckCheck) return;
        tab.WatchingStuck = false;
        if (OnChallengePage(tab)) NotAccepted(tab, $"Security check still showing after {ChallengePolicy.StuckMs / 1000} s");
    }

    private void ClearChallenge(Tab tab)
    {
        _challenges.Reset(tab.Id.ToString());
        tab.StuckCheck++;
        tab.WatchingStuck = false;
        tab.ChallengeLoop = false;
    }

    private void NotAccepted(Tab tab, string detail)
    {
        if (tab.ChallengeLoop) return;
        tab.ChallengeLoop = true;
        _diagnostics.Record(Partition, tab == _jobs ? "jobs tab" : $"tab {tab.Id}", "challenge-loop", tab.Url, detail);
        QueueEmit();
    }

    // ---- Pages that open windows -----------------------------------------------------------------------

    private async void OnJobsNewWindow(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var core = _jobs.Core!;
        e.Handled = true;
        var fromBoard = Navigation.IsJobBoard(core.Source);
        if (fromBoard && Navigation.IsBlank(e.Uri))
        {
            // Jobright opens an empty window first and sends it to the employer's site a moment later. The window must exist
            // for that to work, so it opens out of sight and its first address is taken over by the Jobs tab.
            await OpenPopupAsync(e, 520, 680, hidden: true, onStarted: CapturePopup);
        }
        else if (!Navigation.IsWeb(e.Uri)) return;
        else if (fromBoard && !Navigation.IsOauthHost(e.Uri)) core.Navigate(e.Uri);
        else if (IsRealPopup(e)) await OpenPopupAsync(e, 520, 680, hidden: false);
        else core.Navigate(e.Uri);
    }

    private void CapturePopup(PopupWindow popup, CoreWebView2 core)
    {
        var done = false;
        core.NavigationStarting += (_, nav) =>
        {
            if (done || !Navigation.IsWeb(nav.Uri)) return;
            done = true;
            if (Navigation.IsOauthHost(nav.Uri))
            {
                popup.Reveal();
                return;
            }
            nav.Cancel = true;
            _jobs.Core?.Navigate(nav.Uri);
            // Closing a WebView2 inside its own event is not allowed.
            popup.Dispatcher.BeginInvoke(popup.Close);
        };
        _ = CloseUnusedAsync();

        async Task CloseUnusedAsync()
        {
            await Task.Delay(15_000);
            if (!done && !popup.IsClosed) popup.Close();
        }
    }

    private async void OnWebNewWindow(Tab? tab, CoreWebView2 core, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var source = tab is null ? "pop-up" : $"tab {tab.Id}";
        var target = string.IsNullOrEmpty(e.Uri) ? "about:blank" : e.Uri;
        e.Handled = true;
        if (!Navigation.IsNavigable(target))
        {
            _diagnostics.Record(Partition, source, "popup-blocked", target, "Not a web address");
            return;
        }
        if (!IsRealPopup(e))
        {
            // Ctrl+click opens a tab behind this one, as in any browser.
            OpenTab(target, activate: GetAsyncKeyState(VkControl) >= 0);
            return;
        }
        _diagnostics.Record(Partition, source, "popup-opened", target);
        await OpenPopupAsync(e, 520, 700, hidden: false);
    }

    /// <summary>The page asked for a window of its own (window.open with a size or position), not just for a new tab.</summary>
    private static bool IsRealPopup(CoreWebView2NewWindowRequestedEventArgs e) => e.WindowFeatures.HasSize || e.WindowFeatures.HasPosition;

    private async Task OpenPopupAsync(CoreWebView2NewWindowRequestedEventArgs e, double width, double height, bool hidden, Action<PopupWindow, CoreWebView2>? onStarted = null)
    {
        var deferral = e.GetDeferral();
        var popup = new PopupWindow(_owner(), width, height, hidden);
        try
        {
            var core = await popup.StartAsync(_env!);
            Restrict(core);
            core.NewWindowRequested += (_, next) => OnWebNewWindow(null, core, next);
            onStarted?.Invoke(popup, core);
            e.NewWindow = core;
        }
        catch (Exception ex)
        {
            _diagnostics.Record(Partition, "pop-up", "popup-blocked", e.Uri, ex.Message);
            popup.Close();
        }
        finally
        {
            deferral.Complete();
        }
    }

    private const int VkControl = 0x11;
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    // ---- Telling the screens ---------------------------------------------------------------------------

    private void EmitJobs() => _emit("dice:state", BrowserState());

    /// <summary>One page load raises many events. They are sent as one update.</summary>
    private void QueueEmit()
    {
        if (_emitQueued) return;
        _emitQueued = true;
        _jobs.View.Dispatcher.BeginInvoke(() =>
        {
            _emitQueued = false;
            _emit("browser:tabs", TabsState());
        });
    }

    private static string ReadAsset(string name)
    {
        var path = Path.Combine(Paths.AssetsDir, name);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private sealed record PageError(int Code, string Description, string Url);

    private sealed class Tab(int id, string kind, WebView2 view)
    {
        public int Id { get; } = id;
        public string Kind { get; } = kind;
        public WebView2 View { get; } = view;
        /// <summary>Null until the tab's browser has started.</summary>
        public CoreWebView2? Core { get; set; }
        public string Title { get; set; } = "";
        public string Url { get; set; } = "";
        /// <summary>The address of the page load in progress, after redirects.</summary>
        public string Requested { get; set; } = "";
        public bool Loading { get; set; }
        public PageError? Error { get; set; }
        public bool Crashed { get; set; }
        public int Redirects { get; set; }
        public LoopDetector Reloads { get; } = new(60_000);
        public bool Challenged { get; set; }
        public bool ChallengeLoop { get; set; }
        public bool WatchingStuck { get; set; }
        public int StuckCheck { get; set; }
    }
}
