using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Claude;

/// <summary>
/// Claude.ai in the installed Google Chrome, with its own profile (%APPDATA%\ApplyFlow\claude-chrome, shared with the Electron
/// version, so an existing sign-in stays). Ported from claudeChrome.ts and chromeProcess.ts.
/// </summary>
internal sealed class ChromeHost : IClaudeBrowser
{
    public sealed record Options(string UserDataDir, Func<Window?> Owner, Diagnostics Diagnostics, string? Executable = null, string[]? ExtraArgs = null);

    public const string PartitionName = "chrome:applyflow-claude";
    /// <summary>Chrome windows ApplyFlow uses in the background stand here, outside every screen.</summary>
    private const int Parked = -30_000;

    private readonly Options _options;
    private readonly Process _child;
    private readonly CdpClient _cdp;
    private readonly Dictionary<string, ChromeTab> _tabs = [];
    private string _signInTarget = "";
    private string _workerTarget = "";
    private IntPtr _signInHandle;
    private ChromeTab? _signInPage;
    private SignInWindow? _signInWindow;
    private bool _signInLost;
    private bool _closed;
    private Task _exit = Task.CompletedTask;

    private ChromeHost(Options options, Process child, CdpClient cdp)
    {
        _options = options;
        _child = child;
        _cdp = cdp;
        cdp.On("Target.targetCreated", OnTargetCreated);
        cdp.On("Target.targetInfoChanged", e =>
        {
            if (e["targetInfo"]?["targetId"].AsString() is { } id && _tabs.TryGetValue(id, out var tab)) tab.OnInfo(e["targetInfo"]!["url"].AsString());
        });
        cdp.On("Target.targetDestroyed", e => OnTargetGone(e["targetId"].AsString() ?? ""));
        cdp.On("Target.targetCrashed", e =>
        {
            var id = e["targetId"].AsString() ?? "";
            if (_tabs.ContainsKey(id)) CloseTarget(id);
            OnTargetGone(id);
        });
        cdp.On("Target.detachedFromTarget", e =>
        {
            var session = e["sessionId"].AsString();
            foreach (var tab in _tabs.Values.Where(t => t.SessionId == session).ToList()) Forget(tab);
        });
        _ = WatchExitAsync();
    }

    public string Partition => PartitionName;
    public bool IsAlive => !_closed && !_cdp.Closed;
    public event Action<ClaudeResponse>? MainResponse;

    public static async Task<ChromeHost> LaunchAsync(Options options)
    {
        var exe = options.Executable ?? FindChrome() ?? throw new InvalidOperationException("Google Chrome is not installed.");
        Directory.CreateDirectory(options.UserDataDir);
        await CloseStaleAsync(options.UserDataDir);
        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        string[] args =
        [
            $"--user-data-dir={options.UserDataDir}",
            // Chrome picks a free port and writes it into the profile folder. With a port chosen here it writes nothing, and a
            // Chrome left over from a crash could not be found again.
            "--remote-debugging-port=0",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-features=Translate,CalculateNativeWinOcclusion",
            "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding",
            "--disable-background-timer-throttling",
            $"--window-position={Parked},{Parked}",
            "--window-size=1360,900",
            .. options.ExtraArgs ?? [],
            // Escaped, because an address with spaces and < > does not survive the command line.
            "--app=data:text/html," + Uri.EscapeDataString("<!doctype html><title>Claude.ai</title>"),
        ];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var child = Process.Start(start) ?? throw new InvalidOperationException("Google Chrome did not start.");
        ChromeHost? host = null;
        try
        {
            var cdp = await CdpClient.ConnectAsync(await WaitForChromeAsync(options.UserDataDir, child));
            host = new ChromeHost(options, child, cdp);
            await host.StartAsync();
            return host;
        }
        catch (Exception)
        {
            if (host is null) Kill(child);
            else await host.CloseAsync();
            throw;
        }
    }

    public static string? FindChrome() =>
        new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData }
            .Select(folder => Path.Combine(Environment.GetFolderPath(folder), "Google", "Chrome", "Application", "chrome.exe"))
            .FirstOrDefault(File.Exists);

    // ---- Tabs ------------------------------------------------------------------------------------------

    private async Task StartAsync()
    {
        await _cdp.Send("Target.setDiscoverTargets", new JsonObject { ["discover"] = true });
        var targets = (await _cdp.Send("Target.getTargets"))["targetInfos"] as JsonArray ?? [];
        _signInTarget = targets.FirstOrDefault(t => t?["type"].AsString() == "page")?["targetId"].AsString() ?? "";
        if (_signInTarget.Length == 0) return;
        await SetBoundsAsync(_signInTarget, Parked, Parked, 1100, 760);
        _signInHandle = await FindWindowAsync(w => w.Left < -5000, 6_000);
        if (_signInHandle == IntPtr.Zero) return;
        await Win32.RunAsync(() => Win32.HideFromTaskbar(_signInHandle));
        _signInWindow = new SignInWindow(_options.Owner, _signInHandle, () => _signInPage?.Url ?? "");
    }

    public async Task<IClaudeTab> OpenWorkerAsync()
    {
        var target = await CreateTargetAsync(background: true);
        await SetBoundsAsync(target, Parked, Parked, 1360, 900);
        var tab = await AttachAsync(target, "claude background", background: true);
        _workerTarget = target;
        _ = HideWorkerAsync();
        return tab;
    }

    private async Task HideWorkerAsync()
    {
        var handle = await FindWindowAsync(w => w.Left < -5000 && w.Handle != _signInHandle, 6_000);
        if (handle != IntPtr.Zero) await Win32.RunAsync(() => Win32.HideFromTaskbar(handle));
    }

    public async Task<IClaudeTab> OpenLoginAsync(string url)
    {
        try
        {
            if (await OpenSignInWindowAsync(url) is { } shown) return shown;
        }
        catch (Exception) { /* Chrome's window could not be placed inside ApplyFlow's; a normal Chrome window works too */ }
        return await OpenLoginWindowAsync(url);
    }

    private async Task<IClaudeTab?> OpenSignInWindowAsync(string url)
    {
        if (_signInWindow is not { } window || _signInLost) return null;
        if (_signInPage is null || _signInPage.IsClosed) _signInPage = await AttachAsync(_signInTarget, "claude sign-in", background: false);
        var session = new SignInSession(_signInPage, window);
        var opened = await window.OpenAsync(session.Close);
        // The person closed the window while it was opening. Another window would just flash open and shut.
        if (session.IsClosed) return session;
        if (!opened) return null;
        _ = _signInPage.TryNavigateAsync(url);
        return session;
    }

    private async Task<IClaudeTab> OpenLoginWindowAsync(string url)
    {
        var known = (await WindowsAsync()).Select(w => w.Handle).ToHashSet();
        var target = await CreateTargetAsync(background: false);
        const int width = 1100, height = 840;
        var (left, top) = _options.Owner() is { IsVisible: true } o
            ? ((int)(o.Left + Math.Max(0, (o.ActualWidth - width) / 2)), (int)(o.Top + Math.Max(0, (o.ActualHeight - height) / 2)))
            : (120, 80);
        await SetBoundsAsync(target, left, top, width, height);
        var tab = await AttachAsync(target, "claude sign-in", background: false);
        tab.Handle = await FindWindowAsync(w => w.Left > -5000 && !known.Contains(w.Handle), 5_000);
        tab.Focus();
        _ = tab.TryNavigateAsync(url);
        return tab;
    }

    private async Task<string> CreateTargetAsync(bool background)
    {
        var created = await _cdp.Send("Target.createTarget", new JsonObject { ["url"] = "about:blank", ["newWindow"] = true, ["background"] = background });
        return created["targetId"].AsString() ?? throw new InvalidOperationException("Google Chrome did not open a window.");
    }

    private async Task<ChromeTab> AttachAsync(string target, string source, bool background)
    {
        var attached = await _cdp.Send("Target.attachToTarget", new JsonObject { ["targetId"] = target, ["flatten"] = true });
        var session = attached["sessionId"].AsString() ?? "";
        var tab = new ChromeTab(this, _cdp.OpenSession(session), target, session, source, background);
        _tabs[target] = tab;
        await tab.StartAsync();
        return tab;
    }

    internal void CloseTarget(string target) => _ = Quietly(_cdp.Send("Target.closeTarget", new JsonObject { ["targetId"] = target }));

    internal async Task RaiseAsync(ChromeTab tab)
    {
        await Quietly(_cdp.Send("Target.activateTarget", new JsonObject { ["targetId"] = tab.Target }));
        if (tab.Handle == IntPtr.Zero) return;
        var owner = _options.Owner() is { } w ? new System.Windows.Interop.WindowInteropHelper(w).Handle : IntPtr.Zero;
        await Win32.RunAsync(() => Win32.BringToFront(tab.Handle, owner));
    }

    private async Task SetBoundsAsync(string target, int left, int top, int width, int height)
    {
        try
        {
            var window = (await _cdp.Send("Browser.getWindowForTarget", new JsonObject { ["targetId"] = target }))["windowId"].AsInt();
            await Quietly(_cdp.Send("Browser.setWindowBounds", new JsonObject { ["windowId"] = window, ["bounds"] = new JsonObject { ["windowState"] = "normal" } }));
            await _cdp.Send("Browser.setWindowBounds", new JsonObject
            {
                ["windowId"] = window,
                ["bounds"] = new JsonObject { ["left"] = left, ["top"] = top, ["width"] = width, ["height"] = height },
            });
        }
        catch (InvalidOperationException) { /* the window keeps its place */ }
    }

    // ---- Chrome's windows ------------------------------------------------------------------------------

    private Task<List<Win32.WindowInfo>> WindowsAsync() => Win32.RunAsync(() => Win32.ChromeWindows(_child.Id));

    private async Task<IntPtr> FindWindowAsync(Func<Win32.WindowInfo, bool> match, int withinMs)
    {
        for (var waited = 0; waited < withinMs && !_closed; waited += 120)
        {
            if ((await WindowsAsync()).FirstOrDefault(match) is { } found) return found.Handle;
            await Task.Delay(120);
        }
        return IntPtr.Zero;
    }

    // ---- What Chrome reports ---------------------------------------------------------------------------

    private void OnTargetCreated(JsonObject e)
    {
        // Pop-ups of the hidden tab (not of the sign-in window) are closed. The hidden tab must not sit on the login page,
        // or this closes the account chooser as fast as Claude.ai opens it.
        var info = e["targetInfo"];
        if (info?["type"].AsString() == "page" && _workerTarget.Length > 0 && info["openerId"].AsString() == _workerTarget) CloseTarget(info["targetId"].AsString() ?? "");
    }

    private void OnTargetGone(string target)
    {
        if (_tabs.TryGetValue(target, out var tab)) Forget(tab);
        if (target == _workerTarget) _workerTarget = "";
        if (target != _signInTarget) return;
        _signInLost = true;
        _signInWindow?.Hide();
    }

    private void Forget(ChromeTab tab)
    {
        _tabs.Remove(tab.Target);
        _cdp.CloseSession(tab.SessionId);
        tab.MarkClosed();
    }

    internal void NoteResponse(ClaudeResponse response, string source)
    {
        if (response.Challenge) _options.Diagnostics.Record(Partition, source, "challenge", response.Url, status: response.Status);
        else if (response.Status >= 400) _options.Diagnostics.Record(Partition, source, "http-error", response.Url, status: response.Status);
        MainResponse?.Invoke(response);
    }

    public async Task ResetAsync()
    {
        var sites = new HashSet<string> { "claude.ai", "www.claude.ai", "anthropic.com", "accounts.google.com" };
        try
        {
            var all = await _cdp.Send("Storage.getCookies");
            foreach (var cookie in all["cookies"] as JsonArray ?? []) sites.Add((cookie?["domain"].AsString() ?? "").TrimStart('.'));
        }
        catch (InvalidOperationException) { /* the usual sites are still cleared */ }
        await Quietly(_cdp.Send("Storage.clearCookies"));
        // Chrome clears site data only for the connection of a page, not for the browser's own.
        var page = _tabs.Values.FirstOrDefault(t => !t.IsClosed) ?? (_signInTarget.Length > 0 && !_signInLost ? _signInPage = await AttachAsync(_signInTarget, "claude sign-in", background: false) : null);
        if (page != null)
            foreach (var site in sites.Where(s => s.Length > 0)) await Quietly(page.ClearSiteAsync("https://" + site));
        foreach (var tab in _tabs.Values) tab.Challenged = false;
        _options.Diagnostics.Record(Partition, "settings", "session-reset");
    }

    public Task<object?> ReportAsync() => Task.FromResult<object?>(null);

    // ---- The Chrome process ----------------------------------------------------------------------------

    public Task CloseAsync()
    {
        if (_closed) return _exit;
        if (!_cdp.Closed) _ = Quietly(_cdp.Send("Browser.close"));
        ShutDown(waitMs: 3_000);
        return _exit;
    }

    private async Task WatchExitAsync()
    {
        await _child.WaitForExitAsync();
        ShutDown(waitMs: 0);
    }

    private void ShutDown(int waitMs)
    {
        if (_closed) return;
        _closed = true;
        foreach (var tab in _tabs.Values.ToList()) Forget(tab);
        _exit = ExitAsync(waitMs);
    }

    private async Task ExitAsync(int waitMs)
    {
        try
        {
            using var limit = new CancellationTokenSource(waitMs);
            await _child.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException) { Kill(_child); }
        _cdp.Dispose();
        // Last, because this window holds Chrome's sign-in window. Closing it first takes Chrome's window away while it is in use.
        _signInWindow?.Dispose();
        _signInWindow = null;
    }

    private static void Kill(Process child)
    {
        try { child.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already closed */ }
    }

    /// <summary>
    /// A Chrome left over from a crash still holds the profile, and a new one would hand over to it and exit. Its debugging
    /// address is in the profile folder, so it can be asked to close.
    /// </summary>
    private static async Task CloseStaleAsync(string userDataDir)
    {
        if (DebuggerAddress(userDataDir) is not { } address) return;
        try
        {
            using var cdp = await CdpClient.ConnectAsync(address, 1_500);
            await Task.WhenAny(Quietly(cdp.Send("Browser.close")), Task.Delay(1_500));
            await Task.Delay(800);
        }
        catch (InvalidOperationException) { /* nothing is running there */ }
        try { File.Delete(Path.Combine(userDataDir, PortFile)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Chrome writes it again */ }
    }

    private static async Task<string> WaitForChromeAsync(string userDataDir, Process child)
    {
        var started = Stopwatch.StartNew();
        while (started.ElapsedMilliseconds < 20_000)
        {
            if (child.HasExited) throw new InvalidOperationException("Google Chrome closed before it was ready. Close any other ApplyFlow Chrome window and try again.");
            if (DebuggerAddress(userDataDir) is { } address) return address;
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Google Chrome did not start.");
    }

    private const string PortFile = "DevToolsActivePort";

    /// <summary>The first line of the file is the port, the second the path of Chrome's browser connection.</summary>
    private static string? DebuggerAddress(string userDataDir)
    {
        try
        {
            var lines = File.ReadAllLines(Path.Combine(userDataDir, PortFile));
            return lines.Length >= 2 && int.TryParse(lines[0], out var port) && lines[1].StartsWith('/') ? $"ws://127.0.0.1:{port}{lines[1].Trim()}" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; /* not there yet, or being written */ }
    }

    internal static async Task Quietly(Task work)
    {
        try { await work; }
        catch (Exception) { /* the page or Chrome is gone, which is what the caller wanted or will notice itself */ }
    }

    /// <summary>One use of the sign-in window. The Chrome page behind it stays open and is used again next time.</summary>
    private sealed class SignInSession : IClaudeTab
    {
        private readonly ChromeTab _page;
        private readonly SignInWindow _window;
        private readonly List<Action> _onClosed = [];
        private bool _ended;

        public SignInSession(ChromeTab page, SignInWindow window)
        {
            _page = page;
            _window = window;
            page.OnClosed(Close);
        }

        public int Id => _page.Id;
        public string Url => _page.Url;
        public bool IsClosed => _ended || _page.IsClosed;
        public bool OnChallengePage => !_ended && _page.OnChallengePage;
        public Task LoadAsync(string url, int timeoutMs) => _page.LoadAsync(url, timeoutMs);
        public Task PrepareForNavigationAsync() => _page.PrepareForNavigationAsync();
        public Task<JsonNode?> RunAsync(string code, bool userGesture = false) => _page.RunAsync(code, userGesture);

        public void Focus()
        {
            if (!IsClosed) _window.BringToFront();
        }

        public void OnClosed(Action callback)
        {
            if (_ended) callback();
            else _onClosed.Add(callback);
        }

        public void Close()
        {
            if (_ended) return;
            _ended = true;
            _window.Hide();
            if (!_page.IsClosed) _ = _page.TryNavigateAsync("about:blank");
            foreach (var callback in _onClosed) callback();
        }
    }
}
