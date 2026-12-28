using System.Windows;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.DeepSeek;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Chat;

internal sealed class GptHub
{
    private readonly Func<Store> _store;
    private readonly Func<Window?> _owner;
    private readonly Diagnostics _diagnostics;
    private readonly Action<string, object?> _emit;
    private readonly Action<Action>? _onClaudeChallengeLoop;
    private readonly Func<bool> _quietPrimaryStatus;
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private GptPool? _pool;
    private bool _closed;

    public GptHub(
        Func<Store> store,
        Func<Window?> owner,
        Diagnostics diagnostics,
        Action<string, object?> emit,
        Action<Action>? onClaudeChallengeLoop,
        Func<bool> quietPrimaryStatus)
    {
        _store = store;
        _owner = owner;
        _diagnostics = diagnostics;
        _emit = emit;
        _onClaudeChallengeLoop = onClaudeChallengeLoop;
        _quietPrimaryStatus = quietPrimaryStatus;
        _pages["claude"] = File.ReadAllText(Path.Combine(Paths.AssetsDir, "claude-page.js"));
        _pages["deepseek"] = File.ReadAllText(Path.Combine(Paths.AssetsDir, "deepseek-page.js"));
        _pages["duck"] = File.ReadAllText(Path.Combine(Paths.AssetsDir, "duck-page.js"));
        _pages["gemini"] = File.ReadAllText(Path.Combine(Paths.AssetsDir, "gemini-page.js"));
        _pages["chatgpt"] = File.ReadAllText(Path.Combine(Paths.AssetsDir, "chatgpt-page.js"));
    }

    public ClaudeChat PrimaryClaude => SessionFor("claude").Claude ?? throw new InvalidOperationException("Claude.ai is not ready.");
    public DeepSeekChat PrimaryDeepSeek => SessionFor("deepseek").DeepSeek ?? throw new InvalidOperationException("DeepSeek Chat is not ready.");

    public IReadOnlyList<IGptBackend> Backends
    {
        get { lock (_gate) return _sessions.Values.Select(s => s.Backend).ToList(); }
    }

    public void Attach(GptPool pool) => _pool = pool;

    public void Start()
    {
        foreach (var account in GptProviders.Load(_store()))
            Ensure(account);
    }

    public object AddAccount(string provider)
    {
        if (!GptProviders.Known(provider)) throw new InvalidOperationException("That GPT is not supported.");
        provider = GptProviders.Normalize(provider);
        GptAccount account;
        lock (_gate)
        {
            var current = _sessions.Values.Select(s => s.Account).ToList();
            if (current.Count(a => a.Provider == provider) >= GptProviders.MaxPerProvider)
                throw new InvalidOperationException($"{GptProviders.Label(provider)} already has {GptProviders.MaxPerProvider} accounts.");
            var slot = GptProviders.NextSlot(current, provider);
            account = new GptAccount(GptProviders.Id(provider, slot), provider, slot);
        }
        Ensure(account);
        Persist();
        _pool?.Register(SessionFor(account.Id).Backend);
        var snap = _pool?.Snapshot();
        if (snap != null) _emit("gptPool:status", snap);
        SessionFor(account.Id).Backend.OpenLogin();
        return snap ?? new { added = account.Id };
    }

    public async Task<object> RemoveAccountAsync(string id)
    {
        var session = SessionFor(id);
        if (!session.Account.Extra)
            throw new InvalidOperationException("The first account for each GPT stays connected. Sign out of it instead.");
        await session.CloseAsync();
        lock (_gate) _sessions.Remove(session.Account.Id);
        Persist();
        _pool?.Unregister(session.Account.Id);
        var snap = _pool?.Snapshot() ?? new { };
        _emit("gptPool:status", snap);
        return snap;
    }

    public async Task CloseAsync()
    {
        _closed = true;
        List<Session> sessions;
        lock (_gate) sessions = _sessions.Values.ToList();
        foreach (var session in sessions)
        {
            try { await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) { }
        }
    }

    private Session SessionFor(string id)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(id, out var session)) return session;
        }
        throw new InvalidOperationException("That GPT account is not connected.");
    }

    private void Ensure(GptAccount account)
    {
        lock (_gate)
        {
            if (_sessions.ContainsKey(account.Id) || _closed) return;
        }
        var session = Create(account);
        lock (_gate)
        {
            if (_closed)
            {
                _ = session.CloseAsync();
                return;
            }
            if (_sessions.ContainsKey(account.Id))
            {
                _ = session.CloseAsync();
                return;
            }
            _sessions[account.Id] = session;
        }
        session.StartChecks();
    }

    private Session Create(GptAccount account)
    {
        void Status(ClaudeStatus status)
        {
            if (account.Id == "claude")
            {
                if (!_quietPrimaryStatus()) _emit("claudeChat:status", status);
            }
            else if (account.Id == "deepseek")
            {
                if (!_quietPrimaryStatus()) _emit("deepseekChat:status", status);
            }
            else _emit($"{account.Id}Chat:status", status);
            if (_pool != null) _emit("gptPool:status", _pool.Snapshot());
        }

        if (account.Provider == "claude")
        {
            var chat = new ClaudeChat(Status, () => OpenClaudeAsync(account), _diagnostics, _pages["claude"],
                account.Slot == 1 ? _onClaudeChallengeLoop : null);
            return new Session(account, new ClaudeBackend(chat, account), chat, null, null);
        }
        if (account.Provider == "deepseek")
        {
            var chat = new DeepSeekChat(Status, () => OpenDeepSeekAsync(account), _diagnostics, _pages["deepseek"]);
            return new Session(account, new DeepSeekBackend(chat, account), null, chat, null);
        }
        var site = SiteFor(account);
        var siteChat = new SiteChat(site, Status, () => OpenSiteAsync(account, site), _diagnostics, _pages[account.Provider]);
        return new Session(account, new SiteBackend(siteChat, account), null, null, siteChat);
    }

    private static ChatSite SiteFor(GptAccount account) => account.Provider switch
    {
        "duck" => ChatSites.Duck with { Id = account.Id, Label = account.Label },
        "gemini" => ChatSites.Gemini with { Id = account.Id, Label = account.Label },
        "chatgpt" => ChatSites.ChatGpt with { Id = account.Id, Label = account.Label },
        _ => throw new InvalidOperationException("That GPT is not supported."),
    };

    private async Task<IClaudeBrowser> OpenClaudeAsync(GptAccount account)
    {
        try
        {
            return await ChromeHost.LaunchAsync(new ChromeHost.Options(
                Path.Combine(Paths.DataDir, GptProviders.ChromeDir(account)),
                _owner,
                _diagnostics,
                Partition: account.Slot == 1 ? null : $"chrome:applyflow-{account.Id}",
                AppTitle: account.Label,
                SignInTitle: $"Connect {account.Label}",
                SignInHint: $"ApplyFlow writes your resumes with this {account.Label} account. Finish signing in and any security check below; ApplyFlow never completes them for you."));
        }
        catch (Exception e)
        {
            _diagnostics.Record(account.Slot == 1 ? ChromeHost.PartitionName : $"chrome:applyflow-{account.Id}", "claude chrome", "navigation-error", detail: $"Google Chrome unavailable, using the built-in browser: {e.Message}");
            return new WebViewHost(
                Path.Combine(Paths.DataDir, GptProviders.WebViewDir(account)),
                _owner,
                _diagnostics,
                account.Slot == 1 ? WebViewHost.PartitionName : $"persist:applyflow-{account.Id}",
                account.Label);
        }
    }

    private async Task<IClaudeBrowser> OpenDeepSeekAsync(GptAccount account)
    {
        var partition = account.Slot == 1 ? "chrome:applyflow-deepseek" : $"chrome:applyflow-{account.Id}";
        try
        {
            return await ChromeHost.LaunchAsync(new ChromeHost.Options(
                Path.Combine(Paths.DataDir, GptProviders.ChromeDir(account)),
                _owner,
                _diagnostics,
                Partition: partition,
                AppTitle: account.Label,
                WorldName: account.Slot == 1 ? "applyflow-deepseek" : $"applyflow-{account.Id}",
                SiteHost: "deepseek.com",
                SignInTitle: $"Connect {account.Label}",
                SignInHint: $"ApplyFlow writes your resumes with this {account.Label} account. Finish signing in and any security check below; ApplyFlow never completes them for you.",
                WorkerSites: DeepSeekSite.WorkerSites,
                ResetSites: DeepSeekSite.ResetSites));
        }
        catch (Exception e)
        {
            _diagnostics.Record(partition, "deepseek chrome", "navigation-error", detail: $"Google Chrome unavailable, using the built-in browser: {e.Message}");
            return new WebViewHost(
                Path.Combine(Paths.DataDir, GptProviders.WebViewDir(account)),
                _owner,
                _diagnostics,
                account.Slot == 1 ? "persist:applyflow-deepseek" : $"persist:applyflow-{account.Id}",
                account.Label,
                account.Slot == 1 ? "applyflow-deepseek" : $"applyflow-{account.Id}",
                DeepSeekSite.WorkerAllowed);
        }
    }

    private async Task<IClaudeBrowser> OpenSiteAsync(GptAccount account, ChatSite site)
    {
        var partition = $"chrome:applyflow-{account.Id}";
        try
        {
            return await ChromeHost.LaunchAsync(new ChromeHost.Options(
                Path.Combine(Paths.DataDir, GptProviders.ChromeDir(account)),
                _owner,
                _diagnostics,
                Partition: partition,
                AppTitle: account.Label,
                WorldName: $"applyflow-{account.Id}",
                SiteHost: site.Host,
                SignInTitle: $"Connect {account.Label}",
                SignInHint: $"ApplyFlow writes your resumes with {account.Label}. Finish signing in and any security check below; ApplyFlow never completes them for you.",
                WorkerSites: site.WorkerSites,
                ResetSites: site.ResetSites));
        }
        catch (Exception e)
        {
            _diagnostics.Record(partition, $"{account.Id} chrome", "navigation-error", detail: $"Google Chrome unavailable, using the built-in browser: {e.Message}");
            return new WebViewHost(
                Path.Combine(Paths.DataDir, GptProviders.WebViewDir(account)),
                _owner,
                _diagnostics,
                $"persist:applyflow-{account.Id}",
                account.Label,
                $"applyflow-{account.Id}",
                site.WorkerAllowed);
        }
    }

    private void Persist()
    {
        List<GptAccount> accounts;
        lock (_gate) accounts = _sessions.Values.Select(s => s.Account).ToList();
        GptProviders.Save(_store(), accounts);
    }

    private sealed class Session(GptAccount account, IGptBackend backend, ClaudeChat? claude, DeepSeekChat? deepSeek, SiteChat? site)
    {
        public GptAccount Account { get; } = account;
        public IGptBackend Backend { get; } = backend;
        public ClaudeChat? Claude { get; } = claude;
        public DeepSeekChat? DeepSeek { get; } = deepSeek;
        public SiteChat? Site { get; } = site;

        public void StartChecks()
        {
            if (Claude != null) _ = Claude.RunChecksAsync();
            else if (DeepSeek != null) _ = DeepSeek.RunChecksAsync();
            else if (Site != null) _ = Site.RunChecksAsync();
        }

        public Task CloseAsync()
        {
            if (Claude != null) return Claude.CloseAsync();
            if (DeepSeek != null) return DeepSeek.CloseAsync();
            return Site?.CloseAsync() ?? Task.CompletedTask;
        }
    }
}
