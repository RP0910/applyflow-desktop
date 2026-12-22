using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Claude;

internal enum ChatKind { Research, Titles, Resume }

/// <summary>The model chosen in Settings. Sent to the page script as { id, name, effort }.</summary>
internal sealed record ModelChoice(string Id, string Name, string Effort)
{
    public string NotSelected(string? reason)
    {
        var label = Name != Id && Id.Length > 0 ? $"{Name} ({Id})" : Name;
        return reason switch
        {
            "upgrade" => $"Claude.ai requires a plan upgrade for {label}. Choose another model in Settings.",
            "no-picker" => $"Claude.ai did not show its model menu, so ApplyFlow could not select {label}.",
            _ => $"Claude.ai did not switch this chat to {label}. Choose a model listed in the Claude.ai model menu, then start the job again.",
        };
    }
}

/// <summary>One request from the screens (ClaudeChatCompleteRequest in bridge.ts).</summary>
internal sealed record ChatJob(string RequestId, string Prompt, string Title, int TimeoutMs, ModelChoice? Model)
{
    /// <summary>How the status line names this kind of job.</summary>
    public (string Subject, string Request, string Answer) Words => Kind switch
    {
        ChatKind.Research => ("company research", "company research", "company research"),
        ChatKind.Titles => ("job titles", "job title request", "job titles"),
        _ => ("CV generation", "CV Generate prompt", "CV JSON"),
    };

    public ChatKind Kind
    {
        get
        {
            if (Prompt.Contains("\"task\":\"company_research\"", StringComparison.Ordinal) || Regex.IsMatch(Title, @"^Research\s*[—-]", RegexOptions.IgnoreCase)) return ChatKind.Research;
            if (Prompt.Contains("\"task\":\"suggest_role_titles\"", StringComparison.Ordinal) || Regex.IsMatch(Title, @"^Titles\s*[—-]", RegexOptions.IgnoreCase)) return ChatKind.Titles;
            return ChatKind.Resume;
        }
    }

    /// <summary>A different model or speed in Settings is a different chat, so the next one starts with that choice.</summary>
    public string SlotKey => $"{Kind}:{ClaudeReply.Flat(Title).ToLowerInvariant()}:{(Model is null ? "" : $"{Model.Id} {Model.Effort}")}";

    public static ChatJob From(JsonObject req)
    {
        string Text(string key) => (req[key].AsString() ?? "").Trim();
        string id = Text("model"), name = Text("modelName"), effort = Text("effort");
        var model = id.Length == 0 && name.Length == 0
            ? null
            : new ModelChoice(id, name.Length > 0 ? name : id, effort is "low" or "medium" or "high" ? effort : "model_default");
        var timeout = req["timeoutMs"].AsInt();
        return new ChatJob(
            req["requestId"].AsString() ?? "",
            req["prompt"].AsString() ?? "",
            Text("title") is { Length: > 0 } title ? title : "Company — Role",
            Math.Clamp(timeout == 0 ? 180_000 : timeout, 30_000, 10 * 60_000),
            model);
    }
}

/// <summary>Remembers which chat a job used, for one Tailor and Apply run (retries and the refine pass), not days later.</summary>
internal sealed class ChatSlots(Func<long> now)
{
    private const int KeptMs = 30 * 60_000;
    private readonly Dictionary<string, (string Url, long At)> _slots = [];

    public string? Find(string key) => _slots.TryGetValue(key, out var slot) && now() - slot.At <= KeptMs ? slot.Url : null;

    public void Remember(string key, string url)
    {
        if (ClaudeSite.IsClaudeUrl(url) && Regex.IsMatch(new Uri(url).AbsolutePath, "^/chat/[0-9a-f-]{36}/?$", RegexOptions.IgnoreCase)) _slots[key] = (url, now());
    }

    public void Clear() => _slots.Clear();
}

/// <summary>What Assets/claude-page.js sees on the page.</summary>
internal sealed record PageSnap(string Href, bool Composer, bool Stop, string Assistant, bool Fresh, string Model, bool Challenge, bool SignedOut, bool UsageLimited)
{
    public bool SignedIn => Composer && !SignedOut && !Challenge && ClaudeSite.IsClaudeUrl(Href) && !OnSignInPage(Href);

    public static PageSnap Blank(string href) => new(href, false, false, "", false, "claude.ai", false, OnSignInPage(href), false);

    public static PageSnap From(JsonNode? raw, string href)
    {
        if (raw is not JsonObject r) return Blank(href) with { SignedOut = false };
        bool Is(string key) => r[key].AsBool() == true;
        return new PageSnap(
            r["href"].AsString() ?? href, Is("composer"), Is("stop"), r["assistant"].AsString() ?? "",
            // The page shows an answer after the newest prompt: a reply to it, not an older one.
            Is("fresh"),
            r["model"].AsString() is { Length: > 0 } model ? model : "claude.ai", Is("challenge"), Is("signedOut"), Is("usageLimited"));
    }

    public static bool OnSignInPage(string href) =>
        Uri.TryCreate(href, UriKind.Absolute, out var u)
        && (Regex.IsMatch(u.AbsolutePath, "/login|/magic-link", RegexOptions.IgnoreCase) || Navigation.IsSignInHost(u.Host));
}

/// <summary>The newest prompt and answer of the open conversation.</summary>
internal sealed record ApiReply(bool Ok, string Prompt, string Text, bool Done, string Why)
{
    public static ApiReply Unread(string why) => new(false, "", "", false, why);

    /// <summary>The conversation's newest prompt is the one ApplyFlow just sent, compared on its opening text.</summary>
    public bool Answers(string sent)
    {
        var seen = ClaudeReply.Flat(Prompt);
        var start = ClaudeReply.Flat(sent);
        if (seen.Length < 40) return false;
        var length = Math.Min(300, Math.Min(seen.Length, start.Length));
        return string.CompareOrdinal(seen, 0, start, 0, length) == 0;
    }
}

/// <summary>The page or Chrome stopped answering. The tab is replaced; trying again in it would hang again.</summary>
internal sealed class StuckException(string message) : Exception(message);

/// <summary>The same tab with a time limit on every page script and load, so one frozen page cannot stop all jobs.</summary>
internal sealed class ClaudeTabGuard(IClaudeTab tab, TimeProvider time) : IClaudeTab
{
    private const int RunLimitMs = 30_000;

    public int Id => tab.Id;
    public string Url => tab.Url;
    public bool IsClosed => tab.IsClosed;
    public bool OnChallengePage => tab.OnChallengePage;
    public void Focus() => tab.Focus();
    public void Close() => tab.Close();
    public void OnClosed(Action callback) => tab.OnClosed(callback);

    public Task LoadAsync(string url, int timeoutMs) => Limit(tab.LoadAsync(url, timeoutMs), timeoutMs + 5_000, "Claude.ai did not finish loading.");
    public Task PrepareForNavigationAsync() => Limit(tab.PrepareForNavigationAsync(), 5_000, "Claude.ai did not release the current chat.");
    public Task<JsonNode?> RunAsync(string code, bool userGesture = false) => Limit(tab.RunAsync(code, userGesture), RunLimitMs, "The Claude.ai page stopped responding.", time);

    private Task Limit(Task work, int ms, string message) => Limit(Wrap(work), ms, message, time);

    private static async Task<bool> Wrap(Task work)
    {
        await work;
        return true;
    }

    public static async Task<T> Limit<T>(Task<T> work, int ms, string message, TimeProvider time)
    {
        try { return await work.WaitAsync(TimeSpan.FromMilliseconds(ms), time); }
        catch (TimeoutException) { throw new StuckException(message); }
    }
}
