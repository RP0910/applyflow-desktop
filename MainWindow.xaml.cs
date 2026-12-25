using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ApplyFlow.Desktop.ApplyMind;
using ApplyFlow.Desktop.AutoApply;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Chat;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.DeepSeek;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using WinForms = System.Windows.Forms;

namespace ApplyFlow.Desktop;

public partial class MainWindow : Window
{
    private const string UiOrigin = "https://applyflow.local";
    private const int HotkeyId = 0xAF01;
    private readonly WebView2 _jobsView = new();
    private readonly Diagnostics _diagnostics = new();
    private readonly DispatcherTimer _reminders = new() { Interval = TimeSpan.FromMinutes(1) };
    private volatile Store? _store;
    private ApplyMind.Service? _mind;
    private Sync.Service? _sync;
    private JobsBrowser? _browser;
    private ClaudeChat? _claude;
    private DeepSeekChat? _deepseek;
    private SiteChat? _duck;
    private SiteChat? _gemini;
    private GptPool? _gptPool;
    private CvPrompt? _cvPrompt;
    private AutoApply.Queue? _autoQueue;
    private AutoApply.Runner? _autoApply;
    private IpcRouter? _ipc;
    private DiceInput? _input;
    private BrowserOverlay? _overlay;
    private CoreWebView2Environment? _jobsEnvironment;
    private Rect _pane;
    private bool _paneVisible = true;
    private bool _jobsStarted;
    private bool _editInJobs;
    private WinForms.NotifyIcon? _tray;
    private Action? _onNotificationClick;
    private (WindowStyle Style, WindowState State, ResizeMode Resize)? _beforeFullScreen;
    private bool _quitting;
    private bool _cleanedUp;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await StartAsync();
        Closing += OnClosing;
        Closed += (_, _) => CleanUp();
        LocationChanged += (_, _) => SyncOverlay();
        SizeChanged += (_, _) => SyncOverlay();
        StateChanged += (_, _) => SyncOverlay();
        IsVisibleChanged += (_, _) => SyncOverlay();
        Activated += (_, _) => SyncOverlay();
        UiView.GotFocus += (_, _) => _editInJobs = false;
    }

    private Store Db => _store ?? throw new InvalidOperationException("ApplyFlow is still starting.");


    private async Task StartAsync()
    {
        try
        {
            RequireAsset(Path.Combine(Paths.RendererDir, "index.html"), "The ApplyFlow screens are missing from the C# build output.");
            RequireAsset(Path.Combine(Paths.AssetsDir, "dice-page.js"), "The job-page helper is missing from the C# build output.");
            RequireAsset(Path.Combine(Paths.AssetsDir, "deepseek-page.js"), "The DeepSeek Chat helper is missing from the C# build output.");
            RequireAsset(Path.Combine(Paths.AssetsDir, "duck-page.js"), "The Duck.ai helper is missing from the C# build output.");
            RequireAsset(Path.Combine(Paths.AssetsDir, "gemini-page.js"), "The Gemini helper is missing from the C# build output.");
            RequireAsset(Path.Combine(Paths.AssetsDir, "auto-apply.js"), "The Auto Apply screen helper is missing from the C# build output.");
            RequireAsset(Path.Combine(Paths.AssetsDir, "gpt-connect.js"), "The GPTs screen helper is missing from the C# build output.");
            RequireAsset(Path.Combine(Paths.AssetsDir, "cv-prompt.js"), "The CV prompt screen helper is missing from the C# build output.");
            Directory.CreateDirectory(Paths.DataDir);
            _store = new Store(Path.Combine(Paths.DataDir, "applyflow.sqlite"));
            _mind = new ApplyMind.Service(() => Db, Path.Combine(Paths.DataDir, "applymind.key"));
            _sync = new Sync.Service(() => Db, next => _store = next, Paths.DataDir, () => _ipc?.BaseDir() ?? Paths.DocumentsDir(), _mind, p => Emit("sync:progress", p),
                afterCommit: () => _mind.SyncFromProfile(Db.GetProfileObject(), ProfileSync.Preserve, alreadyBackedUp: true));

            var start = await Task.Run(PrepareKnowledge);
            if (Environment.GetEnvironmentVariable("APPLYMIND_REPORT") is { Length: > 0 } report)
            {
                try { WriteKnowledgeReport(report, start); }
                finally { await QuitAsync(); }
                return;
            }

            await StartScreensAsync();
            await PrepareJobsAsync();
            StartClaude();
            StartDeepSeek();
            StartDuck();
            StartGemini();
            _cvPrompt = new CvPrompt(() => Db);
            _gptPool = new GptPool(() => Db, [
                new ClaudeBackend(_claude!),
                new DeepSeekBackend(_deepseek!),
                new SiteBackend(_duck!),
                new SiteBackend(_gemini!),
            ], Emit, _cvPrompt);
            _autoQueue = new AutoApply.Queue(() => Db);
            _autoQueue.NormalizePausedReasons();
            _autoApply = new AutoApply.Runner(_autoQueue, _browser!, new UiDriver(UiView), EnsureAutoApplyReadyAsync, () => ShowView("apply"), Emit,
                (title, text) => Notify(title, text, FocusWindow));
            _ipc = new IpcRouter(this, () => Db, _mind, _sync, _browser!, _claude!, _deepseek!, _gptPool, _autoApply, _cvPrompt);
            UiView.CoreWebView2.NavigationCompleted += (_, _) =>
            {
                if (start.Error is null) return;
                Emit("applymind:sync-error", new { message = start.Error });
                start = start with { Error = null };
            };
            UiView.CoreWebView2.Navigate(UiOrigin + "/index.html");

            CreateTray();
            RegisterHotkey();
            _reminders.Tick += (_, _) => CheckReminders();
            _reminders.Start();
            _ = CheckRemindersSoonAsync();
            System.Windows.Application.Current.SessionEnding += (_, _) => _quitting = true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            await FailAsync("ApplyFlow needs the Microsoft Edge WebView2 Runtime, which is not installed on this computer.\n\nInstall it from https://developer.microsoft.com/microsoft-edge/webview2/ and start ApplyFlow again.");
        }
        catch (Exception e)
        {
            if (!_quitting) await FailAsync(Paths.IsDevelopment ? e.ToString() : e.Message);
        }
    }

    private static void RequireAsset(string path, string message)
    {
        if (!File.Exists(path)) throw new FileNotFoundException(message, path);
    }

    private async Task FailAsync(string message)
    {
        System.Windows.MessageBox.Show(this, message, "ApplyFlow could not start", MessageBoxButton.OK, MessageBoxImage.Error);
        await QuitAsync();
    }

    private sealed record KnowledgeStart(int HeldForReview, string LogLine, string? Error);

    private KnowledgeStart PrepareKnowledge()
    {
        string? Backup() => _sync!.BackupFor("before-applymind").Path;
        var held = 0;
        try
        {
            held = _mind!.HoldFillerRecords(Backup);
            return new KnowledgeStart(held, _mind.SyncFromProfile(Db.GetProfileObject(), ProfileSync.Preserve, Backup), null);
        }
        catch (Exception e)
        {
            return new KnowledgeStart(held, e.Message, e.Message);
        }
    }

    private void WriteKnowledgeReport(string path, KnowledgeStart start) => File.WriteAllText(path, JsonUtil.Stringify(new
    {
        start.HeldForReview,
        start.LogLine,
        status = _mind!.Status(),
        proposals = start.Error is null ? _mind.Proposals() : Array.Empty<object>(),
        openReviews = JsonUtil.ParseNode(JsonUtil.Stringify(_mind.Reviews()))!.AsArray().Select(r => new { kind = r!["kind"].AsString(), question = r["question"].AsString() }).ToList(),
    }));

    private async Task StartScreensAsync()
    {
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(Paths.DataDir, "webview-ui"));
        await UiView.EnsureCoreWebView2Async(environment);
        var core = UiView.CoreWebView2;
        core.Settings.AreDevToolsEnabled = Paths.IsDevelopment;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(File.ReadAllText(Path.Combine(Paths.AssetsDir, "bridge.js")));
        await core.AddScriptToExecuteOnDocumentCreatedAsync(File.ReadAllText(Path.Combine(Paths.AssetsDir, "layout.js")));
        await core.AddScriptToExecuteOnDocumentCreatedAsync(File.ReadAllText(Path.Combine(Paths.AssetsDir, "auto-apply.js")));
        await core.AddScriptToExecuteOnDocumentCreatedAsync(File.ReadAllText(Path.Combine(Paths.AssetsDir, "gpt-connect.js")));
        await core.AddScriptToExecuteOnDocumentCreatedAsync(File.ReadAllText(Path.Combine(Paths.AssetsDir, "cv-prompt.js")));
        core.SetVirtualHostNameToFolderMapping(new Uri(UiOrigin).Host, Paths.RendererDir, CoreWebView2HostResourceAccessKind.Allow);
        core.WebMessageReceived += OnUiMessage;
        new AnthropicProxy(core, UiOrigin, bytes => _cvPrompt?.ApplyApi(bytes) ?? bytes).Attach();
        core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith(UiOrigin + "/", StringComparison.OrdinalIgnoreCase);
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (!Navigation.IsWeb(e.Uri)) return;
            _browser?.NavigateJobs(e.Uri);
            ShowView("apply");
        };
    }


    private async void OnUiMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (JsonUtil.ParseNode(e.WebMessageAsJson) is not JsonObject msg || msg["kind"].AsString() != "invoke" || _ipc is null) return;
        var id = msg["id"].AsInt();
        string reply;
        try
        {
            var result = await _ipc.Invoke(msg["method"].AsString() ?? "", msg["args"] as JsonArray ?? []);
            reply = JsonUtil.Stringify(new { kind = "result", id, error = (string?)null, result });
        }
        catch (Exception ex)
        {
            reply = JsonUtil.Stringify(new { kind = "result", id, error = string.IsNullOrEmpty(ex.Message) ? "ApplyFlow could not do that." : ex.Message, result = (object?)null });
        }
        Post(reply);
    }

    public void Emit(string eventName, object? payload)
    {
        var message = JsonUtil.Stringify(new { kind = "event", @event = eventName, payload });
        if (Dispatcher.CheckAccess()) Post(message);
        else Dispatcher.BeginInvoke(() => Post(message));
    }

    private void Post(string json)
    {
        if (!_cleanedUp) UiView.CoreWebView2?.PostWebMessageAsJson(json);
    }

    private void ShowView(string view) => Emit("app:navigate", new { view });


    private async Task PrepareJobsAsync()
    {
        _overlay = new BrowserOverlay { Owner = this };
        _overlay.Host.Children.Add(_jobsView);
        _jobsView.SizeChanged += (_, _) => _browser?.FitActive();
        _overlay.PreviewKeyDown += OnPreviewKeyDown;
        _overlay.Activated += (_, _) => _editInJobs = true;
        _overlay.DpiChanged += (_, _) => Dispatcher.BeginInvoke(SyncOverlay);
        _overlay.Closing += (_, e) =>
        {
            if (_quitting) return;
            e.Cancel = true;
            Close();
        };

        _input = new DiceInput(Path.Combine(Path.GetTempPath(), "ApplyFlow-uploads"));
        _browser = new JobsBrowser(_jobsView, _input, _diagnostics, Emit, LastSearch, RememberSearch, () => IsVisible ? this : null);
        _jobsEnvironment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(Paths.DataDir, "webview-jobs"));
        SyncOverlay();
    }

    private string? LastSearch() => Db.KvGetNode(Paths.LastSearchKey).AsString() is { } url && Navigation.IsDiceSearchUrl(url) ? url : null;

    private void RememberSearch(string url)
    {
        if (Navigation.IsDiceSearchUrl(url) && url != LastSearch()) Db.KvSet(Paths.LastSearchKey, url);
    }

    public void SetBrowserBounds(JsonObject b)
    {
        _pane = new Rect(b["x"].AsNumber() ?? 0, b["y"].AsNumber() ?? 0, Math.Max(0, b["width"].AsNumber() ?? 0), Math.Max(0, b["height"].AsNumber() ?? 0));
        SyncOverlay();
    }

    public void SetBrowserVisible(bool visible)
    {
        _paneVisible = visible;
        _browser?.SetVisible(visible);
        SyncOverlay();
    }

    private void SyncOverlay()
    {
        if (_overlay is null || _cleanedUp) return;
        if (_autoApply?.Running == true)
        {
            if (!_jobsStarted && _jobsEnvironment != null) _ = StartJobsAsync(_jobsEnvironment);
            _browser?.SetVisible(true);
            if (!IsVisible || WindowState == WindowState.Minimized || !_paneVisible || _pane.Width <= 2 || _pane.Height <= 2)
            {
                _overlay.ParkOffscreen();
                _browser?.FitActive();
                return;
            }
        }
        else if (!_paneVisible || !IsVisible || WindowState == WindowState.Minimized || _pane.Width <= 2 || _pane.Height <= 2 || PresentationSource.FromVisual(UiView) is null)
        {
            _overlay.Park();
            return;
        }
        var zoom = UiView.ZoomFactor > 0 ? UiView.ZoomFactor : 1;
        _overlay.Place(
            UiView.PointToScreen(new System.Windows.Point(_pane.Left * zoom, _pane.Top * zoom)),
            UiView.PointToScreen(new System.Windows.Point(_pane.Right * zoom, _pane.Bottom * zoom)));
        _browser?.FitActive();
        if (!_jobsStarted && _jobsEnvironment != null) _ = StartJobsAsync(_jobsEnvironment);
    }

    private async Task StartJobsAsync(CoreWebView2Environment environment)
    {
        _jobsStarted = true;
        try
        {
            await _browser!.StartAsync(environment);
        }
        catch (Exception e)
        {
            if (_quitting) return;
            _diagnostics.Record(JobsBrowser.Partition, "jobs tab", "navigation-error", detail: e.Message);
            System.Windows.MessageBox.Show(this, $"The job browser could not start: {e.Message}\n\nRestart ApplyFlow to try again.", Paths.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }


    private void StartClaude()
    {
        _claude = new ClaudeChat(status => EmitChatStatus("claudeChat:status", status), OpenClaudeBrowserAsync, _diagnostics,
            File.ReadAllText(Path.Combine(Paths.AssetsDir, "claude-page.js")), closeSignIn => Dispatcher.BeginInvoke(() => AskAboutCheckLoop(closeSignIn)));
        _ = _claude.RunChecksAsync();
    }

    private async Task<IClaudeBrowser> OpenClaudeBrowserAsync()
    {
        try
        {
            return await ChromeHost.LaunchAsync(new ChromeHost.Options(Path.Combine(Paths.DataDir, "claude-chrome"), () => this, _diagnostics));
        }
        catch (Exception e)
        {
            _diagnostics.Record(ChromeHost.PartitionName, "claude chrome", "navigation-error", detail: $"Google Chrome unavailable, using the built-in browser: {e.Message}");
            return new WebViewHost(Path.Combine(Paths.DataDir, "webview-claude"), () => IsVisible ? this : null, _diagnostics);
        }
    }


    private void StartDeepSeek()
    {
        _deepseek = new DeepSeekChat(status => EmitChatStatus("deepseekChat:status", status), OpenDeepSeekBrowserAsync, _diagnostics,
            File.ReadAllText(Path.Combine(Paths.AssetsDir, "deepseek-page.js")));
        _ = _deepseek.RunChecksAsync();
    }

    private async Task<IClaudeBrowser> OpenDeepSeekBrowserAsync()
    {
        try
        {
            return await ChromeHost.LaunchAsync(new ChromeHost.Options(
                Path.Combine(Paths.DataDir, "deepseek-chrome"), () => this, _diagnostics,
                Partition: "chrome:applyflow-deepseek",
                AppTitle: "DeepSeek Chat",
                WorldName: "applyflow-deepseek",
                SiteHost: "deepseek.com",
                SignInTitle: "Sign in to DeepSeek Chat",
                SignInHint: "ApplyFlow writes your resumes with your DeepSeek Chat account. Finish signing in and any security check below; ApplyFlow never completes them for you.",
                WorkerSites: DeepSeekSite.WorkerSites,
                ResetSites: DeepSeekSite.ResetSites));
        }
        catch (Exception e)
        {
            _diagnostics.Record("chrome:applyflow-deepseek", "deepseek chrome", "navigation-error", detail: $"Google Chrome unavailable, using the built-in browser: {e.Message}");
            return new WebViewHost(Path.Combine(Paths.DataDir, "webview-deepseek"), () => IsVisible ? this : null, _diagnostics,
                "persist:applyflow-deepseek", "DeepSeek Chat", "applyflow-deepseek", DeepSeekSite.WorkerAllowed);
        }
    }

    private void StartDuck()
    {
        _duck = new SiteChat(ChatSites.Duck, status => EmitGpt("duck", status), OpenDuckBrowserAsync, _diagnostics,
            File.ReadAllText(Path.Combine(Paths.AssetsDir, "duck-page.js")));
        _ = _duck.RunChecksAsync();
    }

    private async Task<IClaudeBrowser> OpenDuckBrowserAsync() =>
        await OpenSiteBrowserAsync(ChatSites.Duck, "duck-chrome", "webview-duck");

    private void StartGemini()
    {
        _gemini = new SiteChat(ChatSites.Gemini, status => EmitGpt("gemini", status), OpenGeminiBrowserAsync, _diagnostics,
            File.ReadAllText(Path.Combine(Paths.AssetsDir, "gemini-page.js")));
        _ = _gemini.RunChecksAsync();
    }

    private async Task<IClaudeBrowser> OpenGeminiBrowserAsync() =>
        await OpenSiteBrowserAsync(ChatSites.Gemini, "gemini-chrome", "webview-gemini");

    private async Task<IClaudeBrowser> OpenSiteBrowserAsync(ChatSite site, string chromeDir, string webviewDir)
    {
        try
        {
            return await ChromeHost.LaunchAsync(new ChromeHost.Options(
                Path.Combine(Paths.DataDir, chromeDir), () => this, _diagnostics,
                Partition: $"chrome:applyflow-{site.Id}",
                AppTitle: site.Label,
                WorldName: $"applyflow-{site.Id}",
                SiteHost: site.Host,
                SignInTitle: $"Connect {site.Label}",
                SignInHint: $"ApplyFlow writes your resumes with {site.Label}. Finish signing in and any security check below; ApplyFlow never completes them for you.",
                WorkerSites: site.WorkerSites,
                ResetSites: site.ResetSites));
        }
        catch (Exception e)
        {
            _diagnostics.Record($"chrome:applyflow-{site.Id}", $"{site.Id} chrome", "navigation-error", detail: $"Google Chrome unavailable, using the built-in browser: {e.Message}");
            return new WebViewHost(Path.Combine(Paths.DataDir, webviewDir), () => IsVisible ? this : null, _diagnostics,
                $"persist:applyflow-{site.Id}", site.Label, $"applyflow-{site.Id}", site.WorkerAllowed);
        }
    }

    private void EmitChatStatus(string eventName, ClaudeStatus status)
    {
        if (_gptPool is { UsePool: true, QuietChatStatus: true }) return;
        Emit(eventName, status);
    }

    private void EmitGpt(string id, ClaudeStatus status)
    {
        Emit($"{id}Chat:status", status);
        if (_gptPool != null) Emit("gptPool:status", _gptPool.Snapshot());
    }

    private void AskAboutCheckLoop(Action closeSignIn)
    {
        var keepTrying = new WinForms.TaskDialogButton("Keep trying");
        var openBrowser = new WinForms.TaskDialogButton("Open claude.ai in my browser");
        var openSettings = new WinForms.TaskDialogButton("Open Settings");
        var pressed = WinForms.TaskDialog.ShowDialog(new WindowInteropHelper(this).Handle, new WinForms.TaskDialogPage
        {
            Caption = "Claude.ai security check",
            Heading = "Claude.ai’s security check keeps coming back",
            Text = "Cloudflare, which protects claude.ai, has shown its check several times in a row in the sign-in window. "
                   + "It may not accept this connection from this network right now (VPNs and shared networks make that more likely). ApplyFlow will not keep reloading it.\n\n"
                   + "You can keep trying in the sign-in window, open claude.ai in your usual browser, or switch resume generation to the Claude API in Settings. "
                   + "(Claude.ai Chat resume generation needs the sign-in window; a sign-in in another browser is separate.)",
            Icon = WinForms.TaskDialogIcon.Warning,
            AllowCancel = true,
            DefaultButton = keepTrying,
            Buttons = { keepTrying, openBrowser, openSettings },
        });
        if (pressed == openBrowser) Shell.Open("https://claude.ai/");
        if (pressed != openSettings) return;
        closeSignIn();
        FocusWindow();
        ShowView("settings");
    }


    private async Task CheckRemindersSoonAsync()
    {
        await Task.Delay(5_000);
        CheckReminders();
    }

    private void CheckReminders()
    {
        if (_quitting || Db.KvGetNode(Paths.RemindersKey) is not JsonObject all) return;
        var due = all.Where(r => DateTimeOffset.TryParse(r.Value?["whenIso"].AsString(), System.Globalization.CultureInfo.InvariantCulture, out var at) && at <= DateTimeOffset.Now)
            .Select(r => (Id: r.Key, Label: r.Value!["label"].AsString() ?? "")).ToList();
        if (due.Count == 0) return;
        foreach (var (id, _) in due) all.Remove(id);
        Db.KvSet(Paths.RemindersKey, all);
        Notify(due.Count == 1 ? "Follow-up due" : $"{due.Count} follow-ups due", string.Join("\n", due.Select(d => d.Label)), () =>
        {
            FocusWindow();
            if (due.Count == 1) Emit("app:navigate", new { view = "applications", focus = due[0].Id });
            else ShowView("applications");
        });
    }

    private void Notify(string title, string text, Action onClick)
    {
        _onNotificationClick = onClick;
        _tray?.ShowBalloonTip(8000, title, text.Length == 0 ? title : text[..Math.Min(250, text.Length)], WinForms.ToolTipIcon.Info);
    }

    private void CreateTray()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open ApplyFlow", null, (_, _) => FocusWindow());
        menu.Items.Add("Start Jobright Auto Apply", null, (_, _) => StartAutoApply());
        menu.Items.Add("Retry paused jobs", null, (_, _) => RetryPausedJobs());
        menu.Items.Add("Stop Auto Apply", null, (_, _) => _autoApply?.Stop());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit ApplyFlow", null, async (_, _) => await QuitAsync());
        _tray = new WinForms.NotifyIcon
        {
            Text = Paths.AppName,
            Icon = File.Exists(Paths.IconPath) ? new System.Drawing.Icon(Paths.IconPath, WinForms.SystemInformation.SmallIconSize) : System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) FocusWindow();
        };
        _tray.BalloonTipClicked += (_, _) => _onNotificationClick?.Invoke();
    }

    public void FocusWindow()
    {
        if (_quitting) return;
        Show();
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    private void RegisterHotkey()
    {
        const int altCtrlShift = 0x0001 | 0x0002 | 0x0004, keyF = 0x46;
        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        source.AddHook(OnWindowMessage);
        RegisterHotKey(source.Handle, HotkeyId, altCtrlShift, keyF);
    }

    private IntPtr OnWindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int hotkeyPressed = 0x0312;
        if (message != hotkeyPressed || wParam.ToInt32() != HotkeyId) return IntPtr.Zero;
        FocusWindow();
        FindApplication();
        handled = true;
        return IntPtr.Zero;
    }


    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_quitting || _tray is null) return;
        e.Cancel = true;
        Hide();
        SyncOverlay();
        if (Db.KvGet(Paths.TrayHintKey) is not null) return;
        Db.KvSet(Paths.TrayHintKey, true);
        Notify("ApplyFlow is still running", "ApplyFlow is still running in the system tray (click ^ next to the clock if you don't see it). Click its icon to open it again; right-click it to quit.", FocusWindow);
    }

    private void StartAutoApply()
    {
        if (_autoApply is null) return;
        ShowView("apply");
        _autoApply.Start();
        SyncOverlay();
        Notify("Auto Apply started", "ApplyFlow is applying Jobright Autofill jobs. Blocked jobs stay paused and the next job continues.", FocusWindow);
    }

    private void RetryPausedJobs()
    {
        if (_autoApply is null || _autoQueue is null) return;
        var paused = _autoQueue.Count(AutoApply.Queue.Paused);
        if (paused == 0)
        {
            Notify("No paused jobs", "There are no paused Jobright jobs to try again.", FocusWindow);
            return;
        }
        ShowView("apply");
        _autoApply.RetryPaused();
        SyncOverlay();
        Notify("Retrying paused jobs", $"{paused} paused job(s) are back in the Auto Apply queue.", FocusWindow);
    }

    private async Task EnsureAutoApplyReadyAsync()
    {
        if (_browser is null || _jobsEnvironment is null)
            throw new InvalidOperationException("The job browser is still starting.");
        if (!_jobsStarted) await StartJobsAsync(_jobsEnvironment);
        var start = Environment.TickCount64;
        while (!_browser.JobsStarted || !_browser.JobsReady)
        {
            if (Environment.TickCount64 - start > 45_000)
                throw new InvalidOperationException("The job browser did not finish starting.");
            await Task.Delay(200);
        }
    }

    private async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        _autoApply?.Stop();
        Hide();
        if (_tray != null) _tray.Visible = false;
        try
        {
            if (_claude != null) await _claude.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (_deepseek != null) await _deepseek.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (_duck != null) await _duck.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (_gemini != null) await _gemini.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception) { }
        CleanUp();
    }

    private void CleanUp()
    {
        if (_cleanedUp) return;
        _quitting = true;
        _cleanedUp = true;
        _reminders.Stop();
        if (PresentationSource.FromVisual(this) is HwndSource source) UnregisterHotKey(source.Handle, HotkeyId);
        _ = _claude?.CloseAsync();
        _ = _deepseek?.CloseAsync();
        _ = _duck?.CloseAsync();
        _ = _gemini?.CloseAsync();
        _overlay?.Close();
        _jobsView.Dispose();
        UiView.Dispose();
        _input?.Cleanup();
        _tray?.Dispose();
        _store?.Dispose();
        System.Windows.Application.Current.Shutdown();
    }


    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var action = Keyboard.Modifiers switch
        {
            ModifierKeys.None => e.Key switch
            {
                Key.F5 => ReloadPage,
                Key.F11 => ToggleFullScreen,
                _ => null,
            },
            ModifierKeys.Control or ModifierKeys.Control | ModifierKeys.Shift => e.Key switch
            {
                Key.OemPlus or Key.Add => () => Zoom(1),
                Key.OemMinus or Key.Subtract => () => Zoom(-1),
                _ when Keyboard.Modifiers != ModifierKeys.Control => null,
                Key.D1 => () => ShowView("apply"),
                Key.D2 => () => ShowView("applications"),
                Key.D3 => () => ShowView("library"),
                Key.D4 => () => ShowView("studio"),
                Key.OemComma => () => ShowView("settings"),
                Key.F => FindApplication,
                Key.T => NewBrowserTab,
                Key.D0 or Key.NumPad0 => () => Zoom(0),
                Key.M => () => WindowState = WindowState.Minimized,
                Key.W => Close,
                _ => (Action?)null,
            },
            _ => null,
        };
        if (action is null) return;
        e.Handled = true;
        action();
    }

    private void FindApplication() => Emit("app:navigate", new { view = "applications", search = true });
    private void ReloadPage() => _browser?.ReloadActive();

    private void NewBrowserTab()
    {
        ShowView("apply");
        _browser?.OpenTab(null);
    }

    private void Zoom(int direction)
    {
        UiView.ZoomFactor = direction == 0 ? 1 : Math.Clamp(UiView.ZoomFactor * Math.Pow(1.2, direction / 2.0), 0.5, 3);
        SyncOverlay();
    }

    private void ToggleFullScreen()
    {
        if (_beforeFullScreen is { } before)
        {
            _beforeFullScreen = null;
            WindowState = WindowState.Normal;
            WindowStyle = before.Style;
            ResizeMode = before.Resize;
            WindowState = before.State;
            return;
        }
        _beforeFullScreen = (WindowStyle, WindowState, ResizeMode);
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
    }

    private async void EditPage(object sender, RoutedEventArgs e)
    {
        var view = _editInJobs && _overlay is { IsVisible: true } && _browser != null ? _browser.ActiveView : UiView;
        if (view.CoreWebView2 is not { } core) return;
        if (view != UiView) _overlay!.Activate();
        view.Focus();
        try
        {
            await new WebViewCdp(core).Send("Input.dispatchKeyEvent", new JsonObject { ["type"] = "rawKeyDown", ["commands"] = new JsonArray((string)((FrameworkElement)sender).Tag) });
        }
        catch (Exception) { }
    }

    private void OpenDataFolder(object sender, RoutedEventArgs e) => Shell.Open(Paths.DataDir);
    private void OpenDocumentsFolder(object sender, RoutedEventArgs e) => Shell.Open(_ipc?.BaseDir() ?? Paths.DocumentsDir());
    private async void QuitFromMenu(object sender, RoutedEventArgs e) => await QuitAsync();
    private void ShowView(object sender, RoutedEventArgs e) => ShowView((string)((FrameworkElement)sender).Tag);
    private void FindApplication(object sender, RoutedEventArgs e) => FindApplication();
    private void ReloadPage(object sender, RoutedEventArgs e) => ReloadPage();
    private void NewBrowserTab(object sender, RoutedEventArgs e) => NewBrowserTab();
    private void ResetZoom(object sender, RoutedEventArgs e) => Zoom(0);
    private void ZoomIn(object sender, RoutedEventArgs e) => Zoom(1);
    private void ZoomOut(object sender, RoutedEventArgs e) => Zoom(-1);
    private void ToggleFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();
    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, int modifiers, int key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
}
