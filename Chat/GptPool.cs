using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.DeepSeek;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Chat;

internal interface IGptBackend
{
    string Id { get; }
    string Label { get; }
    ClaudeStatus Status { get; }
    void OpenLogin();
    Task SignOutAsync();
    void Cancel(string requestId);
    Task<ChatResult> CompleteAsync(JsonObject req);
}

internal sealed class ClaudeBackend(ClaudeChat chat) : IGptBackend
{
    public string Id => "claude";
    public string Label => "Claude.ai";
    public ClaudeStatus Status => chat.Status;
    public void OpenLogin() => chat.OpenLogin();
    public Task SignOutAsync() => chat.SignOutAsync();
    public void Cancel(string requestId) => chat.Cancel(requestId);
    public Task<ChatResult> CompleteAsync(JsonObject req) => chat.CompleteAsync(req);
}

internal sealed class DeepSeekBackend(DeepSeekChat chat) : IGptBackend
{
    public string Id => "deepseek";
    public string Label => "DeepSeek Chat";
    public ClaudeStatus Status => chat.Status;
    public void OpenLogin() => chat.OpenLogin();
    public Task SignOutAsync() => chat.SignOutAsync();
    public void Cancel(string requestId) => chat.Cancel(requestId);
    public Task<ChatResult> CompleteAsync(JsonObject req) => chat.CompleteAsync(req);
}

internal sealed class SiteBackend(SiteChat chat) : IGptBackend
{
    public string Id => chat.Site.Id;
    public string Label => chat.Site.Label;
    public ClaudeStatus Status => chat.Status;
    public void OpenLogin() => chat.OpenLogin();
    public Task SignOutAsync() => chat.SignOutAsync();
    public void Cancel(string requestId) => chat.Cancel(requestId);
    public Task<ChatResult> CompleteAsync(JsonObject req) => chat.CompleteAsync(req);
}

internal sealed class GptPool
{
    public const string SettingsKey = "applyflow.gptPool.v1";
    private static readonly string[] DefaultOrder = ["claude", "deepseek", "duck", "gemini"];
    private static readonly TimeSpan LimitHold = TimeSpan.FromMinutes(20);

    private readonly Func<Store> _store;
    private readonly Dictionary<string, IGptBackend> _backends;
    private readonly Action<string, object?> _emit;
    private readonly Dictionary<string, DateTimeOffset> _limitedUntil = [];
    private readonly object _gate = new();
    private string? _activeId;
    private string? _activeRequest;
    private DateTimeOffset _quietUntil;

    public GptPool(Func<Store> store, IEnumerable<IGptBackend> backends, Action<string, object?> emit)
    {
        _store = store;
        _backends = backends.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        _emit = emit;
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
        return new
        {
            usePool = UsePool,
            balance = Balance,
            order,
            nextId,
            providers = order.Select(id =>
            {
                var backend = _backends[id];
                var limited = IsLimited(id);
                return new
                {
                    id,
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
            var cleaned = order.Select(x => x.AsString() ?? "").Where(_backends.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var id in DefaultOrder)
                if (!cleaned.Contains(id, StringComparer.OrdinalIgnoreCase)) cleaned.Add(id);
            current["order"] = new JsonArray(cleaned.Select(id => (JsonNode)id).ToArray());
        }
        if (next["enabled"] is JsonObject flags)
        {
            var enabled = current["enabled"] as JsonObject ?? new JsonObject();
            foreach (var id in DefaultOrder)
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
        if (_backends.TryGetValue(id, out var backend)) backend.OpenLogin();
    }

    public Task SignOutAsync(string id) =>
        _backends.TryGetValue(id, out var backend) ? backend.SignOutAsync() : Task.CompletedTask;

    public void Cancel(string requestId)
    {
        if (requestId.Length == 0) return;
        lock (_gate)
        {
            if (_activeRequest == requestId && _activeId is { } id && _backends.TryGetValue(id, out var active))
                active.Cancel(requestId);
        }
        foreach (var backend in _backends.Values) backend.Cancel(requestId);
    }

    public async Task<ChatResult> CompleteAsync(JsonObject req)
    {
        if (!UsePool) return ChatResult.Fail("input", "GPT pool is turned off.");
        var requestId = req["requestId"].AsString() ?? "";
        var config = Config();
        var enabled = Enabled(config);
        var candidates = Order(config)
            .Where(id => enabled.GetValueOrDefault(id, true))
            .Select(id => _backends[id])
            .ToList();
        if (candidates.Count == 0)
            return ChatResult.Fail("signed_out", "Turn on at least one GPT on the GPTs page.");

        ChatResult? last = null;
        var balance = Balance;
        foreach (var backend in Rank(candidates, balance))
        {
            if (IsLimited(backend.Id)) continue;
            RecordUse(backend.Id);
            Note(backend.Id, requestId);
            Progress(balance
                ? $"Writing with {backend.Label} to keep GPT usage balanced…"
                : $"Trying {backend.Label}…");
            ChatResult result;
            try { result = await backend.CompleteAsync(req); }
            catch (Exception e) { result = ChatResult.Fail("input", e.Message); }
            if (result.Ok)
            {
                ClearLimit(backend.Id);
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
            if (result.Code == "limit") HoldLimit(backend.Id);
            Progress($"{backend.Label} could not finish ({result.Detail ?? result.Code}). Trying the next connected GPT…");
        }

        Note(null, null);
        RestoreChatStatus();
        if (last is null)
            return ChatResult.Fail("limit", "Every connected GPT is at its usage limit or not ready. Connect another GPT on the GPTs page, or wait and try again.");
        return ChatResult.Fail(last.Code ?? "input", last.Detail ?? "No connected GPT could write this reply.");
    }

    public async Task<ChatResult> CompleteOrAsync(JsonObject req, Func<Task<ChatResult>> fallback) =>
        UsePool ? await CompleteAsync(req) : await fallback();

    private List<IGptBackend> Rank(List<IGptBackend> candidates, bool balance)
    {
        var ready = candidates.Where(b => b.Status.State == "ready" && !IsLimited(b.Id));
        var rest = candidates.Where(b => b.Status.State != "ready" && !IsLimited(b.Id));
        if (!balance) return ready.Concat(rest).ToList();
        var usage = Usage(Config());
        int Uses(IGptBackend backend) => usage.GetValueOrDefault(backend.Id);
        return ready.OrderBy(Uses).ThenBy(candidates.IndexOf)
            .Concat(rest.OrderBy(Uses).ThenBy(candidates.IndexOf))
            .ToList();
    }

    private string? NextId(JsonObject config, List<string> order, Dictionary<string, bool> enabled)
    {
        var candidates = order
            .Where(id => enabled.GetValueOrDefault(id, true))
            .Select(id => _backends[id])
            .ToList();
        return Rank(candidates, config["balance"].AsBool() != false).FirstOrDefault()?.Id;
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
        if (_backends.TryGetValue("claude", out var claude)) _emit("claudeChat:status", claude.Status);
        if (_backends.TryGetValue("deepseek", out var deepseek)) _emit("deepseekChat:status", deepseek.Status);
        _emit("gptPool:status", Snapshot());
    }

    private JsonObject Config()
    {
        var saved = _store().KvGetNode(SettingsKey) as JsonObject ?? new JsonObject();
        saved["usePool"] ??= true;
        saved["balance"] ??= true;
        saved["order"] ??= new JsonArray(DefaultOrder.Select(id => (JsonNode)id).ToArray());
        var enabled = saved["enabled"] as JsonObject ?? new JsonObject();
        foreach (var id in DefaultOrder) enabled[id] ??= true;
        saved["enabled"] = enabled;
        saved["usage"] ??= new JsonObject();
        return saved;
    }

    private static Dictionary<string, int> Usage(JsonObject config)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var usage = config["usage"] as JsonObject ?? new JsonObject();
        foreach (var id in DefaultOrder) counts[id] = usage[id].AsInt();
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
        var order = (config["order"] as JsonArray ?? []).Select(x => x.AsString() ?? "").Where(_backends.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var id in DefaultOrder)
            if (!order.Contains(id, StringComparer.OrdinalIgnoreCase) && _backends.ContainsKey(id)) order.Add(id);
        return order;
    }

    private static Dictionary<string, bool> Enabled(JsonObject config)
    {
        var flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var enabled = config["enabled"] as JsonObject ?? new JsonObject();
        foreach (var id in DefaultOrder) flags[id] = enabled[id].AsBool() != false;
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
