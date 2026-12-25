using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.ApplyMind;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Chat;

internal sealed class CvPrompt(Func<Store> store)
{
    public const string SettingsKey = "applyflow.cvPrompt.v1";
    public const string Contract = "APPLYFLOW INTEGRATION CONTRACT";
    public const string JdMarker = "JOB DESCRIPTION (ONLY RUNTIME INPUT REQUIRED; paste the target JD below this line)";
    private const int MaxChars = 400_000;
    private const int Iterations = 210_000;
    private static readonly TimeSpan UnlockFor = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private string? _builtin;
    private DateTimeOffset _unlockedUntil;

    public bool Unlocked
    {
        get { lock (_gate) return DateTimeOffset.UtcNow < _unlockedUntil; }
    }

    public object Snapshot()
    {
        var saved = Saved();
        var custom = CustomText();
        var builtin = Builtin();
        var usingCustom = custom is { Length: > 0 };
        return new
        {
            usingCustom,
            fileName = saved?["fileName"].AsString() ?? "",
            updatedAt = saved?["updatedAt"].AsString() ?? "",
            chars = (usingCustom ? custom! : builtin).Length,
            passwordSet = PasswordSet(saved),
            unlocked = Unlocked,
        };
    }

    public object PublicRecord() => Snapshot();

    public object SetPassword(JsonObject next)
    {
        var password = RequirePassword(next["password"].AsString());
        var confirm = next["confirm"].AsString() ?? "";
        if (password != confirm) throw new InvalidOperationException("The password confirmation does not match.");
        var saved = Saved() ?? new JsonObject();
        if (PasswordSet(saved)) throw new InvalidOperationException("A CV prompt password is already set. Unlock with the current password to change it.");
        WritePassword(saved, password);
        var pending = saved["text"].AsString();
        saved.Remove("text");
        if (!string.IsNullOrWhiteSpace(pending)) Seal(saved, Body(pending));
        else if (ReadPlain(saved) is { Length: > 0 } existing) Seal(saved, existing);
        store().KvSet(SettingsKey, saved);
        UnlockSession();
        return Snapshot();
    }

    public object ChangePassword(JsonObject next)
    {
        var current = next["current"].AsString() ?? "";
        var password = RequirePassword(next["password"].AsString());
        var confirm = next["confirm"].AsString() ?? "";
        if (password != confirm) throw new InvalidOperationException("The password confirmation does not match.");
        var saved = Saved() ?? throw new InvalidOperationException("Set a CV prompt password first.");
        CheckPassword(saved, current);
        var plain = ReadPlain(saved);
        WritePassword(saved, password);
        if (plain is { Length: > 0 }) Seal(saved, plain);
        store().KvSet(SettingsKey, saved);
        UnlockSession();
        return Snapshot();
    }

    public object Unlock(string password)
    {
        var saved = Saved() ?? throw new InvalidOperationException("Set a CV prompt password first.");
        CheckPassword(saved, password);
        UnlockSession();
        return Snapshot();
    }

    public object Lock()
    {
        lock (_gate) _unlockedUntil = DateTimeOffset.MinValue;
        return Snapshot();
    }

    public object Reveal(string password)
    {
        DemandUnlock(password);
        var custom = CustomText();
        var text = custom ?? Builtin();
        return new { text, builtin = custom is null, chars = text.Length };
    }

    public object RevealBuiltin(string password)
    {
        DemandUnlock(password);
        var text = Builtin();
        return new { text, builtin = true, chars = text.Length };
    }

    public object Save(JsonObject next)
    {
        DemandUnlock(next["password"].AsString());
        var text = Body(next["text"].AsString() ?? "");
        if (text.Length == 0) throw new InvalidOperationException("The CV prompt was empty.");
        if (text.Length > MaxChars) throw new InvalidOperationException("The CV prompt is too long.");
        var saved = Saved() ?? throw new InvalidOperationException("Set a CV prompt password first.");
        if (!PasswordSet(saved)) throw new InvalidOperationException("Set a CV prompt password first.");
        saved["fileName"] = (next["fileName"].AsString() ?? "").Trim();
        saved["updatedAt"] = JsonUtil.Now();
        saved.Remove("text");
        Seal(saved, text);
        store().KvSet(SettingsKey, saved);
        UnlockSession();
        return Snapshot();
    }

    public object Clear(string password)
    {
        DemandUnlock(password);
        var saved = Saved();
        if (saved is null) return Snapshot();
        saved.Remove("sealed");
        saved.Remove("text");
        saved.Remove("dek");
        saved["fileName"] = "";
        saved["updatedAt"] = JsonUtil.Now();
        store().KvSet(SettingsKey, saved);
        UnlockSession();
        return Snapshot();
    }

    public object Download(string password)
    {
        DemandUnlock(password);
        var custom = CustomText();
        var text = custom ?? Builtin();
        var name = Saved()?["fileName"].AsString();
        return new
        {
            text,
            fileName = string.IsNullOrWhiteSpace(name) ? "cv-prompt.txt" : name,
        };
    }

    public string? CustomText()
    {
        var saved = Saved();
        if (saved is null) return null;
        var plain = ReadPlain(saved);
        return string.IsNullOrWhiteSpace(plain) ? null : Body(plain);
    }

    public void ApplyChat(JsonObject req)
    {
        if (req["basePrompt"] is null) req["basePrompt"] = req["prompt"].AsString() ?? "";
        if (CustomText() is not { } custom) return;
        var prompt = req["prompt"].AsString() ?? "";
        if (RewriteChat(prompt, custom) is { } next) req["prompt"] = next;
    }

    public IEnumerable<string> ChatFallbacks(JsonObject req)
    {
        var current = req["prompt"].AsString() ?? "";
        var basis = req["basePrompt"].AsString() ?? current;
        var seen = new HashSet<string>(StringComparer.Ordinal) { current };
        if (CompactChat(basis) is { } compact && seen.Add(compact))
            yield return compact;
        if (RewriteChat(basis, Builtin()) is { } builtin && seen.Add(builtin))
            yield return builtin;
        if (ContractOnly(basis) is { } contract && seen.Add(contract))
            yield return contract;
    }

    public static bool PromptTooLong(ChatResult result) =>
        !result.Ok && (result.Detail ?? "").Contains("too long", StringComparison.OrdinalIgnoreCase);

    public byte[] ApplyApi(byte[] body)
    {
        if (CustomText() is not { } custom) return body;
        JsonNode? root;
        try { root = JsonNode.Parse(Encoding.UTF8.GetString(body)); }
        catch (Exception) { return body; }
        if (root is not JsonObject obj || obj["system"] is not JsonNode system) return body;
        if (system is JsonValue value && value.TryGetValue<string>(out var text))
        {
            if (RewriteChat(text, custom) is not { } next) return body;
            obj["system"] = next;
            return Encoding.UTF8.GetBytes(obj.ToJson());
        }
        if (!RewriteSystem(system, custom)) return body;
        return Encoding.UTF8.GetBytes(obj.ToJson());
    }

    public string Builtin()
    {
        if (_builtin is { Length: > 0 }) return _builtin;
        var assets = Path.Combine(Paths.RendererDir, "assets");
        var file = Directory.Exists(assets)
            ? Directory.GetFiles(assets, "index*.js").OrderBy(path => path.Length).FirstOrDefault()
            : null;
        if (file is null) return "";
        var source = File.ReadAllText(file);
        const string startToken = "const eU=`";
        var start = source.IndexOf(startToken, StringComparison.Ordinal);
        if (start < 0) return "";
        start += startToken.Length;
        var end = source.IndexOf("`,wi=", start, StringComparison.Ordinal);
        if (end < 0) return "";
        var raw = source[start..end];
        var marker = raw.IndexOf(JdMarker, StringComparison.Ordinal);
        _builtin = (marker >= 0 ? raw[..marker] : raw).Trim();
        return _builtin;
    }

    private JsonObject? Saved()
    {
        if (store().KvGetNode(SettingsKey) is not JsonObject saved) return null;
        if (saved["text"].AsString() is { Length: > 0 } legacy && saved["sealed"] is null)
        {
            Seal(saved, Body(legacy));
            saved.Remove("text");
            store().KvSet(SettingsKey, saved);
        }
        return saved;
    }

    private static bool PasswordSet(JsonObject? saved) =>
        saved?["hash"].AsString() is { Length: > 0 } && saved["salt"].AsString() is { Length: > 0 };

    private static string RequirePassword(string? password)
    {
        var value = password ?? "";
        if (value.Length < 8) throw new InvalidOperationException("Use a CV prompt password of at least 8 characters.");
        return value;
    }

    private void DemandUnlock(string? password)
    {
        var saved = Saved() ?? throw new InvalidOperationException("Set a CV prompt password first.");
        if (!PasswordSet(saved)) throw new InvalidOperationException("Set a CV prompt password first.");
        if (!string.IsNullOrEmpty(password)) CheckPassword(saved, password);
        else if (!Unlocked) throw new InvalidOperationException("Unlock the CV prompt with its password first.");
        UnlockSession();
    }

    private void UnlockSession()
    {
        lock (_gate) _unlockedUntil = DateTimeOffset.UtcNow + UnlockFor;
    }

    private static void WritePassword(JsonObject saved, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        saved["salt"] = Convert.ToBase64String(salt);
        saved["hash"] = Convert.ToBase64String(Derive(password, salt));
        saved["iterations"] = Iterations;
        saved["passwordSet"] = true;
    }

    private static void CheckPassword(JsonObject saved, string password)
    {
        if (!PasswordSet(saved)) throw new InvalidOperationException("Set a CV prompt password first.");
        var salt = Convert.FromBase64String(saved["salt"].AsString()!);
        var hash = Convert.FromBase64String(saved["hash"].AsString()!);
        var next = Derive(password, salt, saved["iterations"].AsInt(Iterations));
        if (!CryptographicOperations.FixedTimeEquals(hash, next))
            throw new InvalidOperationException("That CV prompt password is not correct.");
    }

    private static byte[] Derive(string password, byte[] salt, int iterations = Iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);

    private static void Seal(JsonObject saved, string text)
    {
        var dek = saved["dek"].AsString() is { Length: > 0 } wrapped
            ? Convert.FromBase64String(SafeStorage.DecryptString(wrapped))
            : RandomNumberGenerator.GetBytes(32);
        saved["dek"] = SafeStorage.EncryptString(Convert.ToBase64String(dek));
        saved["sealed"] = JsonUtil.ParseNode(JsonUtil.Stringify(Crypto.EncryptString(dek, text)));
    }

    private static string? ReadPlain(JsonObject saved)
    {
        if (saved["text"].AsString() is { Length: > 0 } legacy) return legacy;
        if (saved["sealed"] is not JsonObject sealedBlob || saved["dek"].AsString() is not { Length: > 0 } wrapped)
            return null;
        try
        {
            var dek = Convert.FromBase64String(SafeStorage.DecryptString(wrapped));
            var box = new Crypto.Sealed
            {
                Iv = sealedBlob["Iv"].AsString() ?? sealedBlob["iv"].AsString() ?? "",
                Tag = sealedBlob["Tag"].AsString() ?? sealedBlob["tag"].AsString() ?? "",
                Data = sealedBlob["Data"].AsString() ?? sealedBlob["data"].AsString() ?? "",
            };
            return Crypto.DecryptString(dek, box);
        }
        catch
        {
            throw new InvalidOperationException("ApplyFlow could not unlock the saved CV prompt on this Windows account.");
        }
    }

    public static string Body(string prompt)
    {
        var text = prompt.Replace("\uFEFF", "").Replace("\r\n", "\n").Trim();
        var marker = text.IndexOf(JdMarker, StringComparison.Ordinal);
        if (marker >= 0) text = text[..marker];
        var contract = text.IndexOf(Contract, StringComparison.Ordinal);
        if (contract >= 0) text = text[..contract];
        return text.Trim();
    }

    private static string? RewriteChat(string prompt, string custom)
    {
        var at = prompt.IndexOf(Contract, StringComparison.Ordinal);
        if (at < 0) return null;
        if (!prompt.Contains("<CANDIDATE>", StringComparison.Ordinal) && !prompt.Contains("JOB DESCRIPTION", StringComparison.Ordinal))
            return null;
        return custom + "\n\n" + prompt[at..];
    }

    private static string? ContractOnly(string prompt)
    {
        var at = prompt.IndexOf(Contract, StringComparison.Ordinal);
        if (at < 0) return null;
        if (!prompt.Contains("<CANDIDATE>", StringComparison.Ordinal) && !prompt.Contains("JOB DESCRIPTION", StringComparison.Ordinal))
            return null;
        return prompt[at..];
    }

    public string? CompactChat(string prompt)
    {
        var contract = ContractOnly(prompt);
        if (contract is null) return null;
        const string schema = "Return one JSON object only, with no markdown and no text before or after the JSON. Use exactly these keys: company_name, role_title, subtitle, summary, cover_letter, skill_groups, additional_categories, experience. skill_groups and additional_categories are arrays of {category, items}. experience is an array of {company, role_title, location, dates, role_description, bullets}. dates is one string such as Jan 2020 – Present. summary is the professional summary. Do not use professional_summary, start_date, end_date, group, or skills as top-level keys.\n\n";
        return schema + contract;
    }

    private static bool RewriteSystem(JsonNode system, string custom)
    {
        if (system is not JsonArray blocks) return false;
        var joined = string.Join("\n\n", blocks.Select(block => block?["text"].AsString() ?? block.AsString() ?? ""));
        if (!joined.Contains(Contract, StringComparison.Ordinal)) return false;
        foreach (var block in blocks)
        {
            if (block is not JsonObject obj) continue;
            var current = obj["text"].AsString() ?? "";
            if (current.Contains(Contract, StringComparison.Ordinal)) continue;
            if (current.Trim().Length == 0) continue;
            obj["text"] = custom;
            return true;
        }
        return false;
    }
}
