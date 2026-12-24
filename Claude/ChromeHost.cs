using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Windows;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Claude;

internal sealed class ChromeHost : IClaudeBrowser
{
    public sealed record Options(
        string UserDataDir,
        Func<Window?> Owner,
        Diagnostics Diagnostics,
        string? Executable = null,
        string[]? ExtraArgs = null,
        string? Partition = null,
        string AppTitle = "Claude.ai",
        string WorldName = "applyflow-claude",
        string SiteHost = "claude.ai",
        string SignInTitle = "Sign in to Claude.ai",
        string SignInHint = "ApplyFlow writes your resumes with your Claude.ai account. Finish signing in and any security check below; ApplyFlow never completes them for you.",
        string[]? WorkerSites = null,
        string[]? ResetSites = null);

    public const string PartitionName = "chrome:applyflow-claude";
    private static readonly string[] DefaultWorkerSites = ["claude.ai", "anthropic.com", "google.com", "gstatic.com", "microsoftonline.com", "live.com", "apple.com"];
    private static readonly string[] DefaultResetSites = ["claude.ai", "www.claude.ai", "anthropic.com", "accounts.google.com"];
    private const int Parked = -30_000;

    private readonly Options _options;
    private readonly Process _child;
    private readonly CdpClient _cdp;
    private readonly Dictionary<string, ChromeTab> _tabs = [];
    private string _signInTarget = "";
    private string _workerTarget = "";
    private IntPtr _signInHandle;
    private IntPtr _workerHandle;
    private ChromeTab? _signInPage;
    private SignInWindow? _signInWindow;
    private readonly Dictionary<string, IntPtr> _signInPopups = [];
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

    public string Partition => _options.Partition ?? PartitionName;
    internal string WorldName => _options.WorldName;
    internal bool IsSiteUrl(string url) => url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Navigation.IsOnSite(url, _options.SiteHost);
    internal bool WorkerAllowed(string url)
    {
        if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https") return false;
        if (u.Host == "challenges.cloudflare.com") return true;
        return (_options.WorkerSites ?? DefaultWorkerSites).Any(site => Navigation.IsHost(u.Host, site));
    }
    public bool IsAlive => !_closed && !_cdp.Closed;
    public event Action<ClaudeResponse>? MainResponse;

    public static async Task<ChromeHost> LaunchAsync(Options options)
    {
        var exe = options.Executable ?? FindChrome() ?? throw new InvalidOperationException("Google Chrome is not installed.");
        Directory.CreateDirectory(options.UserDataDir);
        await CloseStaleAsync(options.UserDataDir);
        var port = FreePort();
        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        string[] args =
        [
            $"--user-data-dir={options.UserDataDir}",
            $"--remote-debugging-port={port}",
            $"--remote-allow-origins=http://127.0.0.1:{port}",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-features=Translate,CalculateNativeWinOcclusion",
            "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding",
            "--disable-background-timer-throttling",
            $"--window-position={Parked},{Parked}",
            "--window-size=1360,900",
            .. options.ExtraArgs ?? [],
            "--app=data:text/html," + Uri.EscapeDataString("<!doctype html><title>" + options.AppTitle + "</title>"),
        ];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var child = Process.Start(start) ?? throw new InvalidOperationException("Google Chrome did not start.");
        ChromeHost? host = null;
        try
        {
            var address = await WaitForChromeAsync(port, child);
            SaveDebuggerAddress(options.UserDataDir, address);
            var cdp = await CdpClient.ConnectAsync(address);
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
        _signInWindow = new SignInWindow(_options.Owner, _signInHandle, () => _signInPage?.Url ?? "", _options.SiteHost, _options.SignInTitle, _options.SignInHint);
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
        if (handle == IntPtr.Zero) return;
        _workerHandle = handle;
        await Win32.RunAsync(() => Win32.HideFromTaskbar(handle));
    }

    public async Task<IClaudeTab> OpenLoginAsync(string url)
    {
        try
        {
            if (await OpenSignInWindowAsync(url) is { } shown) return shown;
        }
        catch (Exception) { }
        return await OpenLoginWindowAsync(url);
    }

    private async Task<IClaudeTab?> OpenSignInWindowAsync(string url)
    {
        if (_signInWindow is not { } window || _signInLost) return null;
        if (_signInPage is null || _signInPage.IsClosed) _signInPage = await AttachAsync(_signInTarget, "claude sign-in", background: false);
        var session = new SignInSession(_signInPage, window, this);
        var navigating = _signInPage.TryNavigateAsync(url);
        var opened = await window.OpenAsync(session.Close);
        if (session.IsClosed) return session;
        if (!opened) return null;
        _ = navigating;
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
        catch (InvalidOperationException) { }
    }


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


    private void OnTargetCreated(JsonObject e)
    {
        var info = e["targetInfo"];
        if (info?["type"].AsString() != "page") return;
        var target = info["targetId"].AsString() ?? "";
        var opener = info["openerId"].AsString() ?? "";
        if (target.Length == 0) return;
        if (_workerTarget.Length > 0 && opener == _workerTarget) CloseTarget(target);
        else if (_signInTarget.Length > 0 && opener == _signInTarget) _ = ShowSignInPopupAsync(target);
    }

    private void OnTargetGone(string target)
    {
        if (_tabs.TryGetValue(target, out var tab)) Forget(tab);
        _signInPopups.Remove(target);
        if (target == _workerTarget)
        {
            _workerTarget = "";
            _workerHandle = IntPtr.Zero;
        }
        if (target != _signInTarget) return;
        _signInLost = true;
        _signInWindow?.Hide();
    }

    private async Task ShowSignInPopupAsync(string target)
    {
        if (_closed || _signInLost || _signInPopups.ContainsKey(target)) return;
        _signInPopups[target] = IntPtr.Zero;
        IntPtr handle = IntPtr.Zero;
        for (var waited = 0; waited < 6_000 && !_closed && _signInPopups.ContainsKey(target); waited += 120)
        {
            handle = await FindSignInPopupAsync(target);
            if (handle != IntPtr.Zero) break;
            await Task.Delay(120);
        }
        if (handle == IntPtr.Zero || !_signInPopups.ContainsKey(target)) return;
        _signInPopups[target] = handle;
        await PlaceSignInPopupAsync(target, handle, raise: true);
        for (var i = 0; i < 10 && !_closed && _signInPopups.ContainsKey(target); i++)
        {
            await Task.Delay(150);
            var now = await Win32.RunAsync(() => Win32.Bounds(handle));
            if (now is { Left: < -5000 }) await PlaceSignInPopupAsync(target, handle, raise: true);
        }
    }

    private async Task<IntPtr> FindSignInPopupAsync(string target)
    {
        var windows = await WindowsAsync();
        var known = new HashSet<IntPtr>(_signInPopups.Values.Where(h => h != IntPtr.Zero)) { _signInHandle, _workerHandle };
        var candidates = windows.Where(w => !known.Contains(w.Handle)).ToList();
        if (candidates.Count == 0) return IntPtr.Zero;
        try
        {
            var windowId = (await _cdp.Send("Browser.getWindowForTarget", new JsonObject { ["targetId"] = target }))["windowId"].AsInt();
            var bounds = (await _cdp.Send("Browser.getWindowBounds", new JsonObject { ["windowId"] = windowId }))["bounds"];
            var left = bounds?["left"].AsInt() ?? int.MinValue;
            var top = bounds?["top"].AsInt() ?? int.MinValue;
            var width = bounds?["width"].AsInt() ?? 0;
            var height = bounds?["height"].AsInt() ?? 0;
            var matched = candidates.FirstOrDefault(w => Math.Abs(w.Left - left) < 80 && Math.Abs(w.Top - top) < 80 && (width == 0 || Math.Abs(w.Width - width) < 80) && (height == 0 || Math.Abs(w.Height - height) < 80));
            if (matched is not null) return matched.Handle;
        }
        catch (InvalidOperationException) { }
        return candidates.FirstOrDefault(w => w.Left >= -5000)?.Handle
            ?? candidates.FirstOrDefault(w => w.Title.IndexOf("about:blank", StringComparison.OrdinalIgnoreCase) < 0)?.Handle
            ?? candidates[0].Handle;
    }

    private async Task PlaceSignInPopupAsync(string target, IntPtr handle, bool raise)
    {
        var current = await Win32.RunAsync(() => Win32.Bounds(handle));
        if (current is null) return;
        var host = _signInWindow?.Handle ?? IntPtr.Zero;
        var area = host != IntPtr.Zero ? await Win32.RunAsync(() => Win32.Bounds(host)) : null;
        var onScreen = current.Left >= -5000 && current.Top >= -5000;
        var width = onScreen && current.Width is >= 360 and <= 900 ? current.Width : 520;
        var height = onScreen && current.Height is >= 420 and <= 900 ? current.Height : 720;
        int left, top;
        if (onScreen)
        {
            left = current.Left;
            top = current.Top;
        }
        else if (area is not null)
        {
            left = area.Left + Math.Max(0, (area.Width - width) / 2);
            top = area.Top + Math.Max(40, (area.Height - height) / 2);
        }
        else
        {
            left = 120;
            top = 80;
        }
        if (!onScreen) await SetBoundsAsync(target, left, top, width, height);
        var owner = host != IntPtr.Zero ? host : (_options.Owner() is { } w ? new System.Windows.Interop.WindowInteropHelper(w).Handle : IntPtr.Zero);
        await Win32.RunAsync(() =>
        {
            if (!onScreen) Win32.Place(handle, left, top, width, height);
            if (raise) Win32.BringToFront(handle, owner);
        });
    }

    private async Task RaiseSignInPopupsAsync()
    {
        foreach (var (target, handle) in _signInPopups.ToList())
        {
            if (handle == IntPtr.Zero) continue;
            await PlaceSignInPopupAsync(target, handle, raise: true);
        }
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
        var sites = new HashSet<string>(_options.ResetSites ?? DefaultResetSites);
        try
        {
            var all = await _cdp.Send("Storage.getCookies");
            foreach (var cookie in all["cookies"] as JsonArray ?? []) sites.Add((cookie?["domain"].AsString() ?? "").TrimStart('.'));
        }
        catch (InvalidOperationException) { }
        await Quietly(_cdp.Send("Storage.clearCookies"));
        var page = _tabs.Values.FirstOrDefault(t => !t.IsClosed) ?? (_signInTarget.Length > 0 && !_signInLost ? _signInPage = await AttachAsync(_signInTarget, "claude sign-in", background: false) : null);
        if (page != null)
            foreach (var site in sites.Where(s => s.Length > 0)) await Quietly(page.ClearSiteAsync("https://" + site));
        foreach (var tab in _tabs.Values) tab.Challenged = false;
        _options.Diagnostics.Record(Partition, "settings", "session-reset");
    }

    public Task<object?> ReportAsync() => Task.FromResult<object?>(null);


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
        _signInWindow?.Dispose();
        _signInWindow = null;
    }

    private static void Kill(Process child)
    {
        try { child.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static async Task CloseStaleAsync(string userDataDir)
    {
        if (DebuggerAddress(userDataDir) is not { } address) return;
        try
        {
            using var cdp = await CdpClient.ConnectAsync(address, 1_500);
            await Task.WhenAny(Quietly(cdp.Send("Browser.close")), Task.Delay(1_500));
            await Task.Delay(800);
        }
        catch (InvalidOperationException) { }
        try { File.Delete(Path.Combine(userDataDir, PortFile)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<string> WaitForChromeAsync(int port, Process child)
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(800) };
        var started = Stopwatch.StartNew();
        while (started.ElapsedMilliseconds < 20_000)
        {
            if (child.HasExited) throw new InvalidOperationException("Google Chrome closed before it was ready. Close any other ApplyFlow Chrome window and try again.");
            try
            {
                var json = await http.GetStringAsync($"http://127.0.0.1:{port}/json/version");
                if (JsonUtil.ParseNode(json) is JsonObject body && body["webSocketDebuggerUrl"].AsString() is { Length: > 0 } address)
                    return address;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { }
            await Task.Delay(200);
        }
        throw new InvalidOperationException("Google Chrome did not start.");
    }

    private const string PortFile = "DevToolsActivePort";

    private static string? DebuggerAddress(string userDataDir)
    {
        try
        {
            var lines = File.ReadAllLines(Path.Combine(userDataDir, PortFile));
            return lines.Length >= 2 && int.TryParse(lines[0], out var port) && lines[1].StartsWith('/') ? $"ws://127.0.0.1:{port}{lines[1].Trim()}" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void SaveDebuggerAddress(string userDataDir, string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Port <= 0 || url.AbsolutePath.Length < 2) return;
        try { File.WriteAllText(Path.Combine(userDataDir, PortFile), url.Port + "\n" + url.AbsolutePath + "\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static async Task Quietly(Task work)
    {
        try { await work; }
        catch (Exception) { }
    }

    private sealed class SignInSession : IClaudeTab
    {
        private readonly ChromeTab _page;
        private readonly SignInWindow _window;
        private readonly ChromeHost _host;
        private readonly List<Action> _onClosed = [];
        private bool _ended;

        public SignInSession(ChromeTab page, SignInWindow window, ChromeHost host)
        {
            _page = page;
            _window = window;
            _host = host;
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
            if (IsClosed) return;
            _window.BringToFront();
            _ = _host.RaiseSignInPopupsAsync();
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
