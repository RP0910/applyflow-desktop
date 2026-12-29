using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.DeepSeek;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Chat;

internal interface IGptBackend
{
    string Id { get; }
    string Provider { get; }
    int Slot { get; }
    string Label { get; }
    ClaudeStatus Status { get; }
    void OpenLogin();
    Task SignOutAsync();
    void Cancel(string requestId);
    Task<ChatResult> CompleteAsync(JsonObject req);
}

internal sealed class ClaudeBackend(ClaudeChat chat, GptAccount account) : IGptBackend
{
    public string Id => account.Id;
    public string Provider => account.Provider;
    public int Slot => account.Slot;
    public string Label => account.Label;
    public ClaudeStatus Status => chat.Status;
    public void OpenLogin() => chat.OpenLogin();
    public Task SignOutAsync() => chat.SignOutAsync();
    public void Cancel(string requestId) => chat.Cancel(requestId);
    public Task<ChatResult> CompleteAsync(JsonObject req) => chat.CompleteAsync(req);
}

internal sealed class DeepSeekBackend(DeepSeekChat chat, GptAccount account) : IGptBackend
{
    public string Id => account.Id;
    public string Provider => account.Provider;
    public int Slot => account.Slot;
    public string Label => account.Label;
    public ClaudeStatus Status => chat.Status;
    public void OpenLogin() => chat.OpenLogin();
    public Task SignOutAsync() => chat.SignOutAsync();
    public void Cancel(string requestId) => chat.Cancel(requestId);
    public Task<ChatResult> CompleteAsync(JsonObject req) => chat.CompleteAsync(req);
}

internal sealed class SiteBackend(SiteChat chat, GptAccount account) : IGptBackend
{
    public string Id => account.Id;
    public string Provider => account.Provider;
    public int Slot => account.Slot;
    public string Label => account.Label;
    public ClaudeStatus Status => chat.Status;
    public void OpenLogin() => chat.OpenLogin();
    public Task SignOutAsync() => chat.SignOutAsync();
    public void Cancel(string requestId) => chat.Cancel(requestId);
    public Task<ChatResult> CompleteAsync(JsonObject req) => chat.CompleteAsync(req);
}

internal sealed class GptPool
{
    public const string SettingsKey = "applyflow.gptPool.v1";
    private static readonly string[] DefaultOrder = GptProviders.All;
    private static readonly TimeSpan LimitHold = TimeSpan.FromMinutes(20);

    private readonly Func<Store> _store;
    private readonly Dictionary<string, IGptBackend> _backends = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<string, object?> _emit;
    private readonly CvPrompt _cvPrompt;
    private readonly Dictionary<string, DateTimeOffset> _limitedUntil = [];
    private readonly object _gate = new();
    private readonly SemaphoreSlim _run = new(1, 1);
    private string? _activeId;
    private string? _activeRequest;
    private string? _stickTitle;
    private string? _stickId;
    private DateTimeOffset _stickUntil;
    private DateTimeOffset _quietUntil;

    public GptPool(Func<Store> store, IEnumerable<IGptBackend> backends, Action<string, object?> emit, CvPrompt cvPrompt)
    {
        _store = store;
        foreach (var backend in backends) _backends[backend.Id] = backend;
        _emit = emit;
        _cvPrompt = cvPrompt;
    }

    public void Register(IGptBackend backend)
    {
        lock (_gate) _backends[backend.Id] = backend;
        var config = Config();
        var order = Order(config);
        if (!order.Contains(backend.Id, StringComparer.OrdinalIgnoreCase))
        {
            order.Add(backend.Id);
            config["order"] = new JsonArray(order.Select(id => (JsonNode)id).ToArray());
        }
        var enabled = config["enabled"] as JsonObject ?? new JsonObject();
        enabled[backend.Id] ??= true;
        config["enabled"] = enabled;
        _store().KvSet(SettingsKey, config);
        _emit("gptPool:status", Snapshot());
    }

    public void Unregister(string id)
    {
        lock (_gate)
        {
            _backends.Remove(id);
            _limitedUntil.Remove(id);
        }
        var config = Config();
        if (config["order"] is JsonArray order)
            config["order"] = new JsonArray(order.Select(x => x.AsString() ?? "").Where(x => !x.Equals(id, StringComparison.OrdinalIgnoreCase)).Select(x => (JsonNode)x).ToArray());
        if (config["enabled"] is JsonObject enabled) enabled.Remove(id);
        if (config["usage"] is JsonObject usage) usage.Remove(id);
        _store().KvSet(SettingsKey, config);
        _emit("gptPool:status", Snapshot());
    }

    private Dictionary<string, IGptBackend> Backends()
    {
        lock (_gate) return new Dictionary<string, IGptBackend>(_backends, StringComparer.OrdinalIgnoreCase);
    }

    private bool TryBackend(string id, out IGptBackend backend)
    {
        lock (_gate) return _backends.TryGetValue(id, out backend!);
    }

    public bool UsePool => Config()["usePool"].AsBool() != false;

    public bool Balance => Config()["balance"].AsBool() != false;

    public bool Busy
    {
        get { lock (_gate) return _activeRequest is { Length: > 0 }; }
    }

    public bool QuietChatStatus
    {
        get { lock (_gate) return Busy || DateTimeOffset.UtcNow < _quietUntil; }
    }

    public object Snapshot()
    {
        var config = Config();
        var order = Order(config);
        var enabled = Enabled(config);
        var usage = Usage(config);
        var nextId = NextId(config, order, enabled);
        var backends = Backends();
        return new
        {
            usePool = UsePool,
            balance = Balance,
            order,
            nextId,
            catalog = GptProviders.All.Select(provider =>
            {
                var count = backends.Values.Count(b => b.Provider == provider);
                return new
                {
                    id = provider,
                    label = GptProviders.Label(provider),
                    accounts = count,
                    canAdd = count < GptProviders.MaxPerProvider,
                };
            }).ToList(),
            providers = order.Where(backends.ContainsKey).Select(id =>
            {
                var backend = backends[id];
                var limited = IsLimited(id);
                return new
                {
                    id,
                    provider = backend.Provider,
                    slot = backend.Slot,
                    extra = backend.Slot > 1,
                    label = backend.Label,
                    enabled = enabled.GetValueOrDefault(id, true),
                    state = limited ? "limited" : backend.Status.State,
                    detail = limited ? $"{backend.Label} hit a usage limit. ApplyFlow will try another connected GPT." : backend.Status.Detail,
                    checkedAt = backend.Status.CheckedAt,
                    limited,
                    uses = usage.GetValueOrDefault(id),
                    next = id == nextId,
                };
            }).ToList(),
        };
    }

    public object Save(JsonObject next)
    {
        var current = Config();
        if (next["usePool"] is JsonNode use) current["usePool"] = use.AsBool() != false;
        if (next["balance"] is JsonNode balance) current["balance"] = balance.AsBool() != false;
        if (next["order"] is JsonArray order)
        {
            var backends = Backends();
            var cleaned = order.Select(x => x.AsString() ?? "").Where(backends.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var id in backends.Keys)
                if (!cleaned.Contains(id, StringComparer.OrdinalIgnoreCase)) cleaned.Add(id);
            current["order"] = new JsonArray(cleaned.Select(id => (JsonNode)id).ToArray());
        }
        if (next["enabled"] is JsonObject flags)
        {
            var enabled = current["enabled"] as JsonObject ?? new JsonObject();
            foreach (var id in Backends().Keys)
                if (flags[id] is JsonNode flag) enabled[id] = flag.AsBool() != false;
            current["enabled"] = enabled;
        }
        _store().KvSet(SettingsKey, current);
        var snap = Snapshot();
        _emit("gptPool:status", snap);
        return snap;
    }

    public void Open(string id)
    {
        if (TryBackend(id, out var backend)) backend.OpenLogin();
    }

    public Task SignOutAsync(string id) =>
        TryBackend(id, out var backend) ? backend.SignOutAsync() : Task.CompletedTask;

    public void Cancel(string requestId)
    {
        if (requestId.Length == 0) return;
        var backends = Backends();
        lock (_gate)
        {
            if (_activeRequest == requestId && _activeId is { } id && backends.TryGetValue(id, out var active))
                active.Cancel(requestId);
        }
        foreach (var backend in backends.Values) backend.Cancel(requestId);
    }

    public async Task<ChatResult> CompleteAsync(JsonObject req)
    {
        if (!UsePool) return ChatResult.Fail("input", "GPT pool is turned off.");
        await _run.WaitAsync();
        try { return await CompleteCoreAsync(req); }
        finally { _run.Release(); }
    }

    private async Task<ChatResult> CompleteCoreAsync(JsonObject req)
    {
        var requestId = req["requestId"].AsString() ?? "";
        var title = (req["title"].AsString() ?? "").Trim();
        var config = Config();
        var enabled = Enabled(config);
        var backends = Backends();
        var candidates = Order(config)
            .Where(id => enabled.GetValueOrDefault(id, true) && backends.ContainsKey(id))
            .Select(id => backends[id])
            .ToList();
        if (candidates.Count == 0)
            return ChatResult.Fail("signed_out", "Turn on at least one GPT on the GPTs page.");

        ChatResult? last = null;
        var balance = Balance;
        var jobKey = JobKey(title);
        foreach (var backend in Rank(candidates, balance, jobKey))
        {
            if (IsLimited(backend.Id)) continue;
            Note(backend.Id, requestId);
            Progress($"Writing with {backend.Label}…");
            ChatResult result;
            try { result = await CompleteBackendAsync(backend, req); }
            catch (Exception e) { result = ChatResult.Fail("input", e.Message); }
            result = ResumeJson.Normalize(result, req);
            if (result.Ok)
            {
                RecordUse(backend.Id);
                ClearLimit(backend.Id);
                Remember(jobKey, backend.Id, retry: true);
                Note(null, null);
                RestoreChatStatus();
                return result with { Model = result.Model ?? backend.Id };
            }
            last = result;
            if (result.Code == "cancelled")
            {
                Note(null, null);
                RestoreChatStatus();
                return result;
            }
            var stayOnGpt = (result.Detail ?? "").Contains("usable resume JSON", StringComparison.OrdinalIgnoreCase);
            if (result.Code == "limit") HoldLimit(backend.Id);
            Remember(jobKey, backend.Id, retry: stayOnGpt || result.Code is not ("limit" or "signed_out" or "challenge"));
            if (stayOnGpt)
            {
                Note(null, null);
                RestoreChatStatus();
                return result;
            }
            Progress($"{backend.Label} could not finish ({result.Detail ?? result.Code}). Trying the next connected GPT…");
        }

        Note(null, null);
        RestoreChatStatus();
        if (last is null)
            return ChatResult.Fail("limit", "Every connected GPT is at its usage limit or not ready. Connect another GPT on the GPTs page, or wait and try again.");
        return ChatResult.Fail(last.Code ?? "input", last.Detail ?? "No connected GPT could write this reply.");
    }

    public async Task<ChatResult> CompleteOrAsync(JsonObject req, Func<Task<ChatResult>> fallback) =>
        ResumeJson.Normalize(UsePool ? await CompleteAsync(req) : await fallback(), req);

    public async Task<ChatResult> CompleteDeepSeekAsync(JsonObject req, Func<JsonObject, Task<ChatResult>> complete)
    {
        var result = await complete(req);
        if (!CvPrompt.PromptTooLong(result)) return result;
        foreach (var prompt in _cvPrompt.ChatFallbacks(req))
        {
            req["prompt"] = prompt;
            Progress("The GPT rejected the long CV prompt. Trying a shorter prompt…");
            result = await complete(req);
            if (!CvPrompt.PromptTooLong(result)) return result;
        }
        return result;
    }

    private async Task<ChatResult> CompleteBackendAsync(IGptBackend backend, JsonObject req)
    {
        var attempt = req.DeepClone() as JsonObject ?? req;
        if (backend.Provider == "duck") FitDuckPrompt(attempt, req);
        var result = await backend.CompleteAsync(attempt);
        if (backend.Provider is not ("deepseek" or "duck" or "chatgpt") || !CvPrompt.PromptTooLong(result)) return result;
        foreach (var prompt in _cvPrompt.ChatFallbacks(req))
        {
            attempt["prompt"] = prompt;
            Progress($"{backend.Label} rejected the long CV prompt. Trying a shorter prompt…");
            result = await backend.CompleteAsync(attempt);
            if (!CvPrompt.PromptTooLong(result)) return result;
        }
        return result;
    }

    private void FitDuckPrompt(JsonObject attempt, JsonObject req)
    {
        const int limit = 15_500;
        var current = attempt["prompt"].AsString() ?? "";
        var basis = attempt["basePrompt"].AsString() ?? req["basePrompt"].AsString() ?? current;
        var needsSchema = current.Contains(CvPrompt.Contract, StringComparison.Ordinal)
            && !(current.Contains("company_name", StringComparison.Ordinal) && current.Contains("cover_letter", StringComparison.Ordinal));
        if (current.Length <= limit && !needsSchema) return;
        if (current.Contains("\"task\":\"application_answer\"", StringComparison.Ordinal))
        {
            if (current.Length > limit) attempt["prompt"] = current[..limit];
            return;
        }
        if (_cvPrompt.CompactChat(basis) is { } compact && compact.Length <= limit)
        {
            attempt["prompt"] = compact;
            Progress("Duck.ai needs a shorter CV prompt. Using a shorter prompt…");
            return;
        }
        foreach (var prompt in _cvPrompt.ChatFallbacks(req))
        {
            if (prompt.Length > limit) continue;
            attempt["prompt"] = prompt;
            Progress("Duck.ai needs a shorter CV prompt. Using a shorter prompt…");
            return;
        }
    }

    private List<IGptBackend> Rank(List<IGptBackend> candidates, bool balance, string title)
    {
        var ready = candidates.Where(b => b.Status.State == "ready" && !IsLimited(b.Id));
        var rest = candidates.Where(b => b.Status.State != "ready" && !IsLimited(b.Id));
        List<IGptBackend> ranked;
        if (!balance) ranked = ready.Concat(rest).ToList();
        else
        {
            var usage = Usage(Config());
            int Uses(IGptBackend backend) => usage.GetValueOrDefault(backend.Id);
            ranked = ready.OrderBy(Uses).ThenBy(candidates.IndexOf)
                .Concat(rest.OrderBy(Uses).ThenBy(candidates.IndexOf))
                .ToList();
        }
        if (StickId(JobKey(title)) is { } stick && ranked.FindIndex(b => b.Id == stick) is var at && at > 0)
        {
            var keep = ranked[at];
            ranked.RemoveAt(at);
            ranked.Insert(0, keep);
        }
        return ranked;
    }

    private string? StickId(string title)
    {
        lock (_gate)
        {
            if (title.Length == 0 || _stickId is null || DateTimeOffset.UtcNow > _stickUntil) return null;
            return string.Equals(_stickTitle, title, StringComparison.OrdinalIgnoreCase) ? _stickId : null;
        }
    }

    private static string JobKey(string title)
    {
        var text = (title ?? "").Trim();
        if (text.StartsWith("Research — ", StringComparison.OrdinalIgnoreCase)) text = text["Research — ".Length..].Trim();
        else if (text.StartsWith("Research - ", StringComparison.OrdinalIgnoreCase)) text = text["Research - ".Length..].Trim();
        else if (text.StartsWith("Titles — ", StringComparison.OrdinalIgnoreCase)) text = text["Titles — ".Length..].Trim();
        else if (text.StartsWith("Titles - ", StringComparison.OrdinalIgnoreCase)) text = text["Titles - ".Length..].Trim();
        return text;
    }

    private void Remember(string title, string id, bool retry)
    {
        lock (_gate)
        {
            if (!retry || title.Length == 0)
            {
                _stickTitle = null;
                _stickId = null;
                return;
            }
            _stickTitle = title;
            _stickId = id;
            _stickUntil = DateTimeOffset.UtcNow.AddMinutes(10);
        }
    }

    private string? NextId(JsonObject config, List<string> order, Dictionary<string, bool> enabled)
    {
        var backends = Backends();
        var candidates = order
            .Where(id => enabled.GetValueOrDefault(id, true) && backends.ContainsKey(id))
            .Select(id => backends[id])
            .ToList();
        return Rank(candidates, config["balance"].AsBool() != false, "").FirstOrDefault()?.Id;
    }

    private void Note(string? id, string? requestId)
    {
        lock (_gate)
        {
            _activeId = id;
            _activeRequest = requestId;
            if (requestId is null) _quietUntil = DateTimeOffset.UtcNow.AddSeconds(2);
        }
    }

    private void Progress(string detail)
    {
        var status = new ClaudeStatus("ready", detail, JsonUtil.Iso(DateTime.UtcNow));
        _emit("claudeChat:status", status);
        _emit("deepseekChat:status", status);
        _emit("gptPool:status", Snapshot());
    }

    private void RestoreChatStatus()
    {
        if (TryBackend("claude", out var claude)) _emit("claudeChat:status", claude.Status);
        if (TryBackend("deepseek", out var deepseek)) _emit("deepseekChat:status", deepseek.Status);
        _emit("gptPool:status", Snapshot());
    }

    private JsonObject Config()
    {
        var saved = _store().KvGetNode(SettingsKey) as JsonObject ?? new JsonObject();
        saved["usePool"] ??= true;
        saved["balance"] ??= true;
        saved["order"] ??= new JsonArray(DefaultOrder.Select(id => (JsonNode)id).ToArray());
        var enabled = saved["enabled"] as JsonObject ?? new JsonObject();
        foreach (var id in Backends().Keys) enabled[id] ??= true;
        saved["enabled"] = enabled;
        saved["usage"] ??= new JsonObject();
        return saved;
    }

    private Dictionary<string, int> Usage(JsonObject config)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var usage = config["usage"] as JsonObject ?? new JsonObject();
        foreach (var id in Backends().Keys) counts[id] = usage[id].AsInt();
        return counts;
    }

    private void RecordUse(string id)
    {
        lock (_gate)
        {
            var config = Config();
            var usage = config["usage"] as JsonObject ?? new JsonObject();
            usage[id] = usage[id].AsInt() + 1;
            config["usage"] = usage;
            _store().KvSet(SettingsKey, config);
        }
    }

    private List<string> Order(JsonObject config)
    {
        var backends = Backends();
        var order = (config["order"] as JsonArray ?? []).Select(x => x.AsString() ?? "").Where(backends.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var id in DefaultOrder)
            if (!order.Contains(id, StringComparer.OrdinalIgnoreCase) && backends.ContainsKey(id)) order.Add(id);
        foreach (var id in backends.Keys)
            if (!order.Contains(id, StringComparer.OrdinalIgnoreCase)) order.Add(id);
        return order;
    }

    private Dictionary<string, bool> Enabled(JsonObject config)
    {
        var flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var enabled = config["enabled"] as JsonObject ?? new JsonObject();
        foreach (var id in Backends().Keys) flags[id] = enabled[id].AsBool() != false;
        return flags;
    }

    private bool IsLimited(string id)
    {
        lock (_gate) return _limitedUntil.TryGetValue(id, out var until) && until > DateTimeOffset.UtcNow;
    }

    private void HoldLimit(string id)
    {
        lock (_gate) _limitedUntil[id] = DateTimeOffset.UtcNow + LimitHold;
        _emit("gptPool:status", Snapshot());
    }

    private void ClearLimit(string id)
    {
        lock (_gate) _limitedUntil.Remove(id);
    }
}
