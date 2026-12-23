using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ApplyFlow.Desktop.ApplyMind;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Claude;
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
    /// <summary>Replaced when a backup is restored, which happens on a background thread.</summary>
    private volatile Store? _store;
    private ApplyMind.Service? _mind;
    private Sync.Service? _sync;
    private JobsBrowser? _browser;
    private ClaudeChat? _claude;
    private IpcRouter? _ipc;
    private DiceInput? _input;
    private BrowserOverlay? _overlay;
    private CoreWebView2Environment? _jobsEnvironment;
    private Rect _pane;
    private bool _paneVisible = true;
    private bool _jobsStarted;
    /// <summary>The page the person last worked in. A click on the menu takes the focus away from it.</summary>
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

    // ---- Starting --------------------------------------------------------------------------------------

    private async Task StartAsync()
    {
        try
        {
            RequireAsset(Path.Combine(Paths.RendererDir, "index.html"), "The ApplyFlow screens are missing from the C# build output.");
            RequireAsset(Path.Combine(Paths.AssetsDir, "dice-page.js"), "The job-page helper is missing from the C# build output.");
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
            _ipc = new IpcRouter(this, () => Db, _mind, _sync, _browser!, _claude!);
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
            // Closing the window while it starts also ends up here.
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

    /// <summary>Copies saved screening answers into the knowledge store. A failure is shown in the window; the app still starts.</summary>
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

    /// <summary>APPLYMIND_REPORT=file writes what the knowledge store holds and exits, for tests and support.</summary>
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
        core.SetVirtualHostNameToFolderMapping(new Uri(UiOrigin).Host, Paths.RendererDir, CoreWebView2HostResourceAccessKind.Allow);
        core.WebMessageReceived += OnUiMessage;
        new AnthropicProxy(core, UiOrigin).Attach();
        core.NavigationStarting += (_, e) => e.Cancel = !e.Uri.StartsWith(UiOrigin + "/", StringComparison.OrdinalIgnoreCase);
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (!Navigation.IsWeb(e.Uri)) return;
            _browser?.NavigateJobs(e.Uri);
            ShowView("apply");
        };
    }

    // ---- Messages between the screens and the app ------------------------------------------------------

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

    /// <summary>Safe from any thread. It does not wait, because the caller may hold the database.</summary>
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

    // ---- The job browser -------------------------------------------------------------------------------

    private async Task PrepareJobsAsync()
    {
        _overlay = new BrowserOverlay { Owner = this };
        _overlay.Host.Children.Add(_jobsView);
        _jobsView.SizeChanged += (_, _) => _browser?.FitActive();
        _overlay.PreviewKeyDown += OnPreviewKeyDown;
        _overlay.Activated += (_, _) => _editInJobs = true;
        _overlay.DpiChanged += (_, _) => Dispatcher.BeginInvoke(SyncOverlay);
        // Alt+F4 there means the app, not the pane.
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

    /// <summary>Where the screens leave room for the job pages, in the page's own pixels.</summary>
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
        if (!_paneVisible || !IsVisible || WindowState == WindowState.Minimized || _pane.Width <= 2 || _pane.Height <= 2 || PresentationSource.FromVisual(UiView) is null)
        {
            _overlay.Park();
            return;
        }
        // Page pixels follow the zoom of the screens. PointToScreen adds the scaling of the monitor.
        var zoom = UiView.ZoomFactor > 0 ? UiView.ZoomFactor : 1;
        _overlay.Place(
            UiView.PointToScreen(new System.Windows.Point(_pane.Left * zoom, _pane.Top * zoom)),
            UiView.PointToScreen(new System.Windows.Point(_pane.Right * zoom, _pane.Bottom * zoom)));
        _browser?.FitActive();
        if (!_jobsStarted && _jobsEnvironment != null) _ = StartJobsAsync(_jobsEnvironment);
    }

    /// <summary>A WebView2 needs a visible window, so the jobs page starts when its pane is first shown.</summary>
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

    // ---- Claude.ai -------------------------------------------------------------------------------------

    private void StartClaude()
    {
        _claude = new ClaudeChat(status => Emit("claudeChat:status", status), OpenClaudeBrowserAsync, _diagnostics,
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

    // ---- Reminders and the tray ------------------------------------------------------------------------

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
        // Windows shows one notification per tray icon, so several reminders share it.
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
        // Restore, not "Normal": a window that was maximized before it was minimized is maximized again.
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

    // ---- Closing ---------------------------------------------------------------------------------------

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Without the tray icon (the app did not finish starting) a hidden window could not be opened again.
        if (_quitting || _tray is null) return;
        e.Cancel = true;
        Hide();
        if (Db.KvGet(Paths.TrayHintKey) is not null) return;
        Db.KvSet(Paths.TrayHintKey, true);
        Notify("ApplyFlow is still running", "ApplyFlow is still running in the system tray (click ^ next to the clock if you don't see it). Click its icon to open it again; right-click it to quit.", FocusWindow);
    }

    private async Task QuitAsync()
    {
        if (_quitting) return;
        _quitting = true;
        Hide();
        if (_tray != null) _tray.Visible = false;
        try
        {
            // Chrome saves the Claude.ai session while it closes.
            if (_claude != null) await _claude.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception) { /* quitting must not wait for it */ }
        CleanUp();
    }

    /// <summary>Also runs when Windows shuts down, or when the window is closed before the app finished starting.</summary>
    private void CleanUp()
    {
        if (_cleanedUp) return;
        _quitting = true;
        _cleanedUp = true;
        _reminders.Stop();
        if (PresentationSource.FromVisual(this) is HwndSource source) UnregisterHotKey(source.Handle, HotkeyId);
        _ = _claude?.CloseAsync();
        _overlay?.Close();
        _jobsView.Dispose();
        UiView.Dispose();
        _input?.Cleanup();
        _tray?.Dispose();
        _store?.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    // ---- Menu and keys ---------------------------------------------------------------------------------

    /// <summary>Also gets the keys pressed in the job pages, which are in a window of their own.</summary>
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

    /// <summary>One step in (1) or out (-1), as in Electron and Chrome, or back to 100% (0).</summary>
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
        // A window that is already maximized keeps its size and leaves the taskbar visible, so it goes through Normal.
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
        catch (Exception) { /* the page is loading; there is nothing to edit */ }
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
