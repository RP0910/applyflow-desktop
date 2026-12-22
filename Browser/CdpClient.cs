using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Browser;

/// <summary>
/// DevTools protocol of a running Chrome over its web socket. Messages are read and parsed in the background; replies and
/// events arrive on the thread that connected (the window's thread), in the order Chrome sent them.
/// </summary>
internal sealed class CdpClient : ICdp, IDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly SynchronizationContext _home = SynchronizationContext.Current ?? new SynchronizationContext();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<int, TaskCompletionSource<JsonObject>> _pending = [];
    private readonly Dictionary<string, Action<JsonObject>> _handlers = [];
    private readonly Dictionary<string, Session> _sessions = [];
    /// <summary>Events someone listens to. The rest (a busy page sends thousands) are dropped before they reach the window's thread.</summary>
    private readonly ConcurrentDictionary<string, bool> _wanted = new();
    private int _next;

    private CdpClient() => _ws.Options.Proxy = null;

    public bool Closed { get; private set; }

    public static async Task<CdpClient> ConnectAsync(string url, int timeoutMs = 10_000)
    {
        var client = new CdpClient();
        try
        {
            using var limit = new CancellationTokenSource(timeoutMs);
            await client._ws.ConnectAsync(new Uri(url), limit.Token);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
            client.Dispose();
            throw new InvalidOperationException("Could not connect to Chrome.");
        }
        _ = Task.Run(client.ReadAsync);
        return client;
    }

    public Task<JsonObject> Send(string method, JsonObject? args = null) => Send(method, args, null);

    public void On(string eventName, Action<JsonObject> handler) => Listen(_handlers, eventName, handler);

    /// <summary>A page Chrome attached this connection to (Target.attachToTarget with flatten).</summary>
    public ICdp OpenSession(string sessionId) => _sessions[sessionId] = new Session(this, sessionId);

    public void CloseSession(string sessionId) => _sessions.Remove(sessionId);

    private void Listen(Dictionary<string, Action<JsonObject>> handlers, string eventName, Action<JsonObject> handler)
    {
        _wanted[eventName] = true;
        handlers[eventName] = handlers.TryGetValue(eventName, out var others) ? others + handler : handler;
    }

    private async Task<JsonObject> Send(string method, JsonObject? args, string? sessionId)
    {
        if (Closed) throw new InvalidOperationException("Chrome closed.");
        var id = ++_next;
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        var body = new JsonObject { ["id"] = id, ["method"] = method };
        if (args != null) body["params"] = args;
        if (sessionId != null) body["sessionId"] = sessionId;
        try
        {
            // A web socket allows one send at a time.
            await _sending.WaitAsync();
            try { await _ws.SendAsync(System.Text.Encoding.UTF8.GetBytes(body.ToJson()), WebSocketMessageType.Text, true, _stop.Token); }
            finally { _sending.Release(); }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            _pending.Remove(id);
            throw new InvalidOperationException("Chrome closed.");
        }
        return await answer.Task;
    }

    private async Task ReadAsync()
    {
        var buffer = new byte[1 << 16];
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var read = await _ws.ReceiveAsync(buffer, _stop.Token);
                if (read.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, read.Count);
                if (!read.EndOfMessage) continue;
                var text = System.Text.Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                if (JsonUtil.ParseNode(text) is not JsonObject msg) continue;
                if (msg["id"] is null && !_wanted.ContainsKey(msg["method"].AsString() ?? "")) continue;
                _home.Post(_ => Handle(msg), null);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { /* Chrome closed, or Dispose */ }
        _home.Post(_ => ShutDown(), null);
    }

    private void Handle(JsonObject msg)
    {
        if (msg["id"] is not null)
        {
            if (!_pending.Remove(msg["id"].AsInt(), out var answer)) return;
            if (msg["error"] is { } error) answer.TrySetException(new InvalidOperationException(error["message"].AsString() ?? "Chrome rejected a command."));
            else answer.TrySetResult(msg["result"] as JsonObject ?? new JsonObject());
            return;
        }
        var handlers = _handlers;
        if (msg["sessionId"].AsString() is { } sessionId)
        {
            if (!_sessions.TryGetValue(sessionId, out var session)) return;
            handlers = session.Handlers;
        }
        if (handlers.TryGetValue(msg["method"].AsString()!, out var handler)) handler(msg["params"] as JsonObject ?? new JsonObject());
    }

    private void ShutDown()
    {
        if (Closed) return;
        Closed = true;
        foreach (var answer in _pending.Values) answer.TrySetException(new InvalidOperationException("Chrome closed."));
        _pending.Clear();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _ws.Dispose();
        ShutDown();
    }

    private sealed class Session(CdpClient client, string id) : ICdp
    {
        public Dictionary<string, Action<JsonObject>> Handlers { get; } = [];
        public Task<JsonObject> Send(string method, JsonObject? args = null) => client.Send(method, args, id);
        public void On(string eventName, Action<JsonObject> handler) => client.Listen(Handlers, eventName, handler);
    }
}
