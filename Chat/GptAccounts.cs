using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Chat;

internal sealed record GptAccount(string Id, string Provider, int Slot)
{
    public bool Extra => Slot > 1;
    public string Label => GptProviders.Label(Provider, Slot);
}

internal static class GptProviders
{
    public const int MaxPerProvider = 8;
    public const string AccountsKey = "applyflow.gptAccounts.v1";
    public static readonly string[] All = ["claude", "deepseek", "chatgpt", "duck", "gemini"];

    public static bool Known(string? provider) =>
        All.Contains(provider ?? "", StringComparer.OrdinalIgnoreCase);

    public static string Normalize(string provider) =>
        All.First(id => id.Equals(provider, StringComparison.OrdinalIgnoreCase));

    public static string Id(string provider, int slot) =>
        slot <= 1 ? Normalize(provider) : $"{Normalize(provider)}-{slot}";

    public static string Label(string provider, int slot = 1)
    {
        var name = Normalize(provider) switch
        {
            "claude" => "Claude.ai",
            "deepseek" => "DeepSeek Chat",
            "chatgpt" => "ChatGPT",
            "duck" => "Duck.ai",
            "gemini" => "Gemini",
            _ => provider,
        };
        return slot <= 1 ? name : $"{name} · account {slot}";
    }

    public static GptAccount Primary(string provider) => new(Id(provider, 1), Normalize(provider), 1);

    public static List<GptAccount> Defaults() => All.Select(Primary).ToList();

    public static List<GptAccount> Load(Store store)
    {
        var accounts = Defaults();
        var saved = store.KvGetNode(AccountsKey) as JsonObject;
        foreach (var node in saved?["extras"] as JsonArray ?? [])
        {
            if (node is not JsonObject item) continue;
            var provider = item["provider"].AsString();
            var slot = item["slot"].AsInt();
            if (!Known(provider) || slot < 2 || slot > MaxPerProvider) continue;
            provider = Normalize(provider!);
            var id = Id(provider, slot);
            if (accounts.Any(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) continue;
            if (accounts.Count(a => a.Provider == provider) >= MaxPerProvider) continue;
            accounts.Add(new GptAccount(id, provider, slot));
        }
        return accounts
            .OrderBy(a => Array.IndexOf(All, a.Provider))
            .ThenBy(a => a.Slot)
            .ToList();
    }

    public static void Save(Store store, IEnumerable<GptAccount> accounts)
    {
        var extras = new JsonArray();
        foreach (var account in accounts.Where(a => a.Extra).OrderBy(a => Array.IndexOf(All, a.Provider)).ThenBy(a => a.Slot))
        {
            extras.Add(new JsonObject
            {
                ["id"] = account.Id,
                ["provider"] = account.Provider,
                ["slot"] = account.Slot,
            });
        }
        store.KvSet(AccountsKey, new JsonObject { ["extras"] = extras });
    }

    public static int NextSlot(IEnumerable<GptAccount> accounts, string provider)
    {
        provider = Normalize(provider);
        var used = accounts.Where(a => a.Provider == provider).Select(a => a.Slot).ToHashSet();
        for (var slot = 2; slot <= MaxPerProvider; slot++)
            if (!used.Contains(slot)) return slot;
        throw new InvalidOperationException($"{Label(provider)} already has {MaxPerProvider} connected accounts.");
    }

    public static string ChromeDir(GptAccount account) =>
        account.Slot <= 1 ? $"{account.Provider}-chrome" : $"{account.Provider}-chrome-{account.Slot}";

    public static string WebViewDir(GptAccount account) =>
        account.Slot <= 1 ? $"webview-{account.Provider}" : $"webview-{account.Provider}-{account.Slot}";
}
