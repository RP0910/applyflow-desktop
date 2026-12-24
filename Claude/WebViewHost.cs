using System.Text.Json.Nodes;
using System.Windows;
using ApplyFlow.Desktop.Browser;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ApplyFlow.Desktop.Claude;

internal sealed class WebViewHost(
    string userDataDir,
    Func<Window?> owner,
    Diagnostics diagnostics,
    string partition = WebViewHost.PartitionName,
    string appTitle = "Claude.ai",
    string worldName = "applyflow-claude",
    Func<string, bool>? workerAllowed = null) : IClaudeBrowser
{
    public const string PartitionName = "persist:applyflow-claude";
    private readonly List<WebViewTab> _tabs = [];
    private CoreWebView2Environment? _env;
    private readonly Func<string, bool> _workerAllowed = workerAllowed ?? ClaudeSite.WorkerAllowed;
    private readonly string _worldName = worldName;

    public string Partition => partition;
    public bool IsAlive => true;
    public event Action<ClaudeResponse>? MainResponse;

    public async Task<IClaudeTab> OpenWorkerAsync()
    {
        var window = new Window
        {
            Title = appTitle + " session",
            Width = 1360,
            Height = 900,
            Left = -32_000,
            Top = -32_000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        var tab = await OpenAsync(window, "claude background");
        var core = tab.Core;
        core.IsMuted = true;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.NavigationStarting += (_, e) => e.Cancel = !_workerAllowed(e.Uri);
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.ScriptDialogOpening += (_, e) =>
        {
            if (e.Kind == CoreWebView2ScriptDialogKind.Beforeunload) e.Accept();
        };
        return tab;
    }

    public async Task<IClaudeTab> OpenLoginAsync(string url)
    {
        var parent = owner();
        var window = new Window
        {
            Title = "Sign in to " + appTitle,
            Width = 1100,
            Height = 840,
            Owner = parent,
            WindowStartupLocation = parent is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        var tab = await OpenAsync(window, "claude sign-in");
        tab.Core.NewWindowRequested += async (_, e) =>
        {
            e.Handled = true;
            if (!e.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !Navigation.IsBlank(e.Uri)) return;
            var deferral = e.GetDeferral();
            var popup = new PopupWindow(window, 520, 760, hidden: false);
            try { e.NewWindow = await popup.StartAsync(_env!); }
            catch (Exception) { popup.Close(); }
            finally { deferral.Complete(); }
        };
        tab.Core.Navigate(url);
        return tab;
    }

    public async Task ResetAsync()
    {
        if (_tabs.FirstOrDefault() is { } tab)
        {
            await tab.Core.Profile.ClearBrowsingDataAsync();
        }
        else
        {
            var opened = (WebViewTab)await OpenWorkerAsync();
            await opened.Core.Profile.ClearBrowsingDataAsync();
            opened.Close();
        }
        foreach (var open in _tabs) open.Challenged = false;
        diagnostics.Record(Partition, "settings", "session-reset");
    }

    public async Task<object?> ReportAsync() => await JobsBrowser.StorageReportAsync(Partition, _tabs.FirstOrDefault()?.Core);

    public Task CloseAsync()
    {
        foreach (var tab in _tabs.ToList()) tab.Close();
        return Task.CompletedTask;
    }

    private async Task<WebViewTab> OpenAsync(Window window, string source)
    {
        _env ??= await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
        var view = new WebView2();
        window.Content = view;
        window.Show();
        try
        {
            await view.EnsureCoreWebView2Async(_env);
        }
        catch (Exception)
        {
            window.Close();
            throw;
        }
        var tab = new WebViewTab(window, view, _worldName);
        await tab.StartAsync();
        _tabs.Add(tab);
        tab.OnClosed(() => _tabs.Remove(tab));
        tab.Core.WebResourceResponseReceived += (_, e) =>
        {
            if (!tab.IsPageLoad(e.Request.Uri)) return;
            var headers = e.Response.Headers;
            tab.Challenged = headers.Contains("cf-mitigated") && headers.GetHeader("cf-mitigated").Contains("challenge", StringComparison.OrdinalIgnoreCase);
            var status = e.Response.StatusCode;
            if (tab.Challenged) diagnostics.Record(Partition, source, "challenge", e.Request.Uri, status: status);
            else if (status >= 400) diagnostics.Record(Partition, source, "http-error", e.Request.Uri, status: status);
            MainResponse?.Invoke(new ClaudeResponse(tab.Id, e.Request.Uri, status, tab.Challenged));
        };
        return tab;
    }

    private sealed class WebViewTab : IClaudeTab
    {
        private static int _lastId;
        private readonly Window _window;
        private readonly WebViewCdp _cdp;
        private readonly IsolatedWorld _world;
        private string _loading = "";

        public WebViewTab(Window window, WebView2 view, string worldName)
        {
            _window = window;
            Core = view.CoreWebView2;
            _cdp = new WebViewCdp(Core);
            _world = new IsolatedWorld(_cdp, worldName);
            Core.NavigationStarting += (_, e) => _loading = e.Uri;
            Core.NavigationCompleted += (_, _) => _loading = "";
            window.Closed += (_, _) =>
            {
                IsClosed = true;
                view.Dispose();
            };
        }

        public int Id { get; } = ++_lastId;
        public CoreWebView2 Core { get; }
        public bool Challenged { get; set; }
        public bool IsClosed { get; private set; }
        public string Url => IsClosed ? "" : Core.Source;
        public bool OnChallengePage => !IsClosed && (Challenged || Navigation.IsChallengeTitle(Core.DocumentTitle));

        public Task StartAsync() => _cdp.Send("Page.enable");

        public bool IsPageLoad(string url) => _loading.Length > 0 && url.Split('#')[0] == _loading.Split('#')[0];

        public async Task LoadAsync(string url, int timeoutMs)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Done(object? sender, CoreWebView2NavigationCompletedEventArgs e)
            {
                if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
                if (e.IsSuccess || e.HttpStatusCode >= 400) loaded.TrySetResult();
                else loaded.TrySetException(new InvalidOperationException($"Could not open the chat page ({e.WebErrorStatus})."));
            }
            Core.NavigationCompleted += Done;
            try
            {
                Core.Navigate(url);
                await loaded.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("Could not open the chat page before the time limit.");
            }
            finally
            {
                if (!IsClosed) Core.NavigationCompleted -= Done;
            }
        }

        public Task PrepareForNavigationAsync() => IsClosed ? Task.CompletedTask : _cdp.Evaluate(ClaudeSite.ReleaseUnload, userGesture: true);

        public Task<JsonNode?> RunAsync(string code, bool userGesture = false) =>
            IsClosed ? Task.FromException<JsonNode?>(new InvalidOperationException("The chat window closed.")) : _world.RunAsync(code, userGesture);

        public void Focus()
        {
            if (IsClosed) return;
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
        }

        public void Close()
        {
            if (!IsClosed) _window.Close();
        }

        public void OnClosed(Action callback)
        {
            if (IsClosed) callback();
            else _window.Closed += (_, _) => callback();
        }
    }
}
