using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Browser;

/// <summary>The last events of the built-in browser and the Claude.ai session, shown under "Built-in browser" in the app.</summary>
internal sealed class Diagnostics
{
    private const int MaxEvents = 300;
    private readonly List<JsonObject> _events = [];

    public void Record(string partition, string source, string kind, string? url = null, string? detail = null, int? status = null, int? code = null)
    {
        var e = new JsonObject { ["at"] = JsonUtil.Now(), ["partition"] = partition, ["source"] = source, ["kind"] = kind };
        if (!string.IsNullOrEmpty(url)) e["url"] = Navigation.RedactUrl(url);
        if (status != null) e["status"] = status;
        if (code != null) e["code"] = code;
        if (detail != null) e["detail"] = detail;
        lock (_events)
        {
            _events.Add(e);
            if (_events.Count > MaxEvents) _events.RemoveAt(0);
        }
    }

    public List<JsonObject> Events()
    {
        lock (_events) return [.. _events];
    }
}

/// <summary>Counts how often something happened within a time window.</summary>
internal sealed class LoopDetector(int windowMs, Func<long>? clock = null)
{
    private readonly Dictionary<string, List<long>> _hits = [];
    private readonly Func<long> _now = clock ?? (() => Environment.TickCount64);

    public int Note(string key)
    {
        if (!_hits.TryGetValue(key, out var hits)) _hits[key] = hits = [];
        var now = _now();
        hits.RemoveAll(t => now - t >= windowMs);
        hits.Add(now);
        return hits.Count;
    }

    public void Reset(string key) => _hits.Remove(key);
}

/// <summary>When a site's security check is treated as not accepting this browser.</summary>
internal static class ChallengePolicy
{
    public const int LoopCount = 3;
    public const int LoopWindowMs = 3 * 60_000;
    public const int StuckMs = 60_000;
}
