using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.ApplyMind;

internal sealed record ScrapedField(string Source, string Question, string Control, string[] Options, bool Required, bool Legal, string? Name);

internal static class FormScrape
{
    private static readonly Regex LabelTag = new(@"<(label|legend)\b[^>]*>([\s\S]*?)</\1>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex RequiredMark = new(@"\s*\*\s*(\(required\))?\s*$|\s*\(required\)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LegalText = new(
        @"privacy policy|acknowledge|responsible use policy|i confirm i have read|by checking this box|consent to (processing|collecting|retaining)|arbitration|demographic (data|consent)|process(?:es)? data in accordance|retain(?:ing)? your data",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PrivacyConsentText = new(
        @"store my data|may store|personal data and cv|personal data|consent to (?:the )?(?:processing|collecting|retaining|storing)|privacy.{0,24}(?:policy|notice|consent)|cookie (?:policy|notice)|\bgdpr\b|data processing|process(?:es)? (?:my |your )?data|retain(?:ing)? (?:your|my) data|data retention|may store my data and contact me|may contact me|processing of (?:my |your )?personal data|consent to store|i have read and (?:accept|agree|consent).{0,80}(?:privacy|cookie|personal data)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ShortConsentLabel = new(
        @"^(i agree|i consent|agree|consent|yes|checked|i have read)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex HardLegalAttestation = new(
        @"\barbitration\b|e-?sign|\bcertify\b|true and (?:complete|accurate)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex GenericConsentLabel = new(
        @"terms (?:and|&) conditions|terms of (?:use|service)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly HashSet<string> SkipLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "attach", "enter manually", "apply", "submit", "back to jobs", "acknowledge",
        "resume/cv", "cover letter", "pick date...", "start typing...",
    };
    private static readonly HashSet<string> SkipTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "input_file", "input_hidden", "hidden", "file", "submit", "button",
    };

    public static string FixturesDir()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "ApplyMind", "Fixtures");
        if (Directory.Exists(bundled)) return bundled;
        var besideAssets = Path.Combine(Paths.AssetsDir, "ApplyMind", "Fixtures");
        if (Directory.Exists(besideAssets)) return besideAssets;
        return bundled;
    }

    public static string Fingerprint()
    {
        var dir = FixturesDir();
        if (!Directory.Exists(dir)) return "";
        var parts = Directory.GetFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Select(f => Path.GetFileName(f) + ":" + new FileInfo(f).Length + ":" + File.GetLastWriteTimeUtc(f).Ticks);
        return string.Join("|", parts);
    }

    public static List<ScrapedField> Load()
    {
        var dir = FixturesDir();
        var fields = new List<ScrapedField>();
        if (!Directory.Exists(dir)) return fields;
        foreach (var file in Directory.GetFiles(dir, "*.html").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            fields.AddRange(ParseHtml(Path.GetFileName(file), File.ReadAllText(file)));
        fields.AddRange(ParseQuestionInventory(Path.Combine(dir, "scraped-questions.json")));
        fields.AddRange(ParseWordingInventory(Path.Combine(dir, "scraped-wordings.json")));
        fields.AddRange(ParseFieldInventory(Path.Combine(dir, "scraped-fields.json")));
        return Dedup(fields);
    }

    public static List<ScrapedField> ParseHtml(string source, string html)
    {
        var fields = new List<ScrapedField>();
        foreach (var key in new[] { "questions", "location_questions" })
            fields.AddRange(ParseGreenhouseQuestions(source, ExtractJson(html, key)));
        if (ExtractJson(html, "demographic_questions") is JsonObject demo)
            fields.AddRange(ParseGreenhouseQuestions(source, demo["questions"]));
        if (ExtractJson(html, "compliance") is JsonArray compliance)
        {
            foreach (var block in compliance.OfType<JsonObject>())
                fields.AddRange(ParseGreenhouseQuestions(source, block["questions"]));
        }
        fields.AddRange(ParseHtmlControls(source, html, fields));
        return Dedup(fields);
    }

    private static List<ScrapedField> ParseGreenhouseQuestions(string source, JsonNode? node)
    {
        var fields = new List<ScrapedField>();
        if (node is not JsonArray questions) return fields;
        foreach (var item in questions.OfType<JsonObject>())
        {
            var question = CleanQuestion(item["label"].AsString() ?? item["name"].AsString() ?? "");
            if (question.Length == 0 || SkipLabels.Contains(question)) continue;
            var required = item["required"].AsBool() == true;
            var ghFields = item["fields"] as JsonArray ?? [];
            foreach (var field in ghFields.OfType<JsonObject>())
            {
                var type = field["type"].AsString() ?? "";
                if (SkipTypes.Contains(type)) continue;
                var name = field["name"].AsString();
                var options = ReadOptions(field["values"]);
                var control = ControlFromGreenhouse(type, name, question, options, htmlHasCombobox: true);
                fields.Add(new ScrapedField(source, question, control, options, required, IsLegal(question, options), name));
            }
        }
        return fields;
    }

    private static List<ScrapedField> ParseHtmlControls(string source, string html, List<ScrapedField> known)
    {
        var seen = known.Select(f => Questions.Canonicalize(f.Question)).ToHashSet(StringComparer.Ordinal);
        foreach (var option in known.SelectMany(f => f.Options))
        {
            var optionKey = Questions.Canonicalize(option);
            if (optionKey.Length > 0) seen.Add(optionKey);
        }
        var fields = new List<ScrapedField>();
        foreach (Match match in LabelTag.Matches(html))
        {
            var question = CleanQuestion(match.Groups[2].Value);
            if (question.Length < 2 || SkipLabels.Contains(question)) continue;
            var canonical = Questions.Canonicalize(question);
            if (canonical.Length == 0 || seen.Contains(canonical)) continue;
            var window = html.Substring(match.Index, Math.Min(1800, html.Length - match.Index));
            var control = ControlFromHtml(window, []);
            var options = control is "checkbox" or "radio" ? NearbyOptions(window) : [];
            seen.Add(canonical);
            fields.Add(new ScrapedField(source, question, control, options, question.Contains('*') || window.Contains("required", StringComparison.OrdinalIgnoreCase), IsLegal(question, options), null));
        }
        return fields;
    }

    private static List<ScrapedField> ParseQuestionInventory(string path)
    {
        var fields = new List<ScrapedField>();
        if (!File.Exists(path)) return fields;
        if (JsonUtil.ParseNode(File.ReadAllText(path)) is not JsonArray items) return fields;
        foreach (var item in items.OfType<JsonObject>())
        {
            var question = CleanQuestion(item["question"].AsString() ?? "");
            if (question.Length == 0 || SkipLabels.Contains(question)) continue;
            var options = Strings(item["options"]);
            var control = options.Length > 1 ? "combobox" : options.Length == 1 ? "checkbox" : "text";
            fields.Add(new ScrapedField("scraped-questions.json", question, control, options, false, IsLegal(question, options), null));
        }
        return fields;
    }

    private static List<ScrapedField> ParseFieldInventory(string path)
    {
        var fields = new List<ScrapedField>();
        if (!File.Exists(path)) return fields;
        if (JsonUtil.ParseNode(File.ReadAllText(path)) is not JsonArray items) return fields;
        foreach (var item in items.OfType<JsonObject>())
        {
            var question = CleanQuestion(item["question"].AsString() ?? "");
            if (question.Length == 0 || SkipLabels.Contains(question)) continue;
            var options = Strings(item["options"]);
            var control = item["control"].AsString() is { Length: > 0 } c ? c : options.Length > 1 ? "combobox" : "text";
            fields.Add(new ScrapedField(item["source"].AsString() ?? "scraped-fields.json", question, control, options, item["required"].AsBool() == true, item["legal"].AsBool() == true || IsLegal(question, options), item["name"].AsString()));
        }
        return fields;
    }

    private static List<ScrapedField> ParseWordingInventory(string path)
    {
        var fields = new List<ScrapedField>();
        if (!File.Exists(path)) return fields;
        if (JsonUtil.ParseNode(File.ReadAllText(path)) is not JsonArray items) return fields;
        foreach (var item in items.OfType<JsonObject>())
        {
            var question = CleanQuestion(item["question"].AsString() ?? "");
            if (question.Length == 0) continue;
            var options = Strings(item["options"]);
            var control = options.Length > 1 ? "combobox" : options.Length == 1 ? "checkbox" : "text";
            fields.Add(new ScrapedField("scraped-wordings.json", question, control, options, false, IsLegal(question, options), item["factKey"].AsString()));
        }
        return fields;
    }

    private static List<ScrapedField> Dedup(List<ScrapedField> fields)
    {
        var best = new Dictionary<string, ScrapedField>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var key = field.Source + "\n" + Questions.Canonicalize(field.Question);
            if (!best.TryGetValue(key, out var current) || field.Options.Length > current.Options.Length)
                best[key] = field;
        }
        return best.Values.ToList();
    }

    private static string ControlFromGreenhouse(string type, string? name, string question, string[] options, bool htmlHasCombobox)
    {
        if (type is "textarea") return "textarea";
        if (type is "multi_value_multi_select") return "checkbox";
        if (type is "multi_value_single_select" or "multi_value_multi_select") return htmlHasCombobox ? "combobox" : "select";
        if (type is "input_text" && (name is "candidate_location" or "location" || question.Contains("location", StringComparison.OrdinalIgnoreCase)))
            return "combobox";
        if (options.Length > 1) return "combobox";
        if (options.Length == 1) return "checkbox";
        return "text";
    }

    private static string ControlFromHtml(string window, string[] options)
    {
        if (window.Contains("<textarea", StringComparison.OrdinalIgnoreCase)) return "textarea";
        if (window.Contains("role=\"combobox\"", StringComparison.OrdinalIgnoreCase) || window.Contains("select__input", StringComparison.OrdinalIgnoreCase))
            return "combobox";
        if (window.Contains("<select", StringComparison.OrdinalIgnoreCase)) return "select";
        var boxes = Regex.Matches(window, @"type=""checkbox""", RegexOptions.IgnoreCase).Count;
        if (boxes > 0 || window.Contains("fieldset", StringComparison.OrdinalIgnoreCase) && options.Length > 0) return "checkbox";
        if (Regex.IsMatch(window, @"type=""radio""", RegexOptions.IgnoreCase)) return "radio";
        return "text";
    }

    private static string[] NearbyOptions(string window)
    {
        var options = new List<string>();
        foreach (Match match in LabelTag.Matches(window).Skip(1))
        {
            var text = CleanQuestion(match.Groups[2].Value);
            if (text.Length == 0 || SkipLabels.Contains(text) || options.Contains(text, StringComparer.OrdinalIgnoreCase)) continue;
            if (text.Contains('?') || text.StartsWith("Do ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Are ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Will ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Have ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("What ", StringComparison.OrdinalIgnoreCase))
                break;
            options.Add(text);
            if (options.Count >= 20) break;
        }
        return options.ToArray();
    }

    private static string[] ReadOptions(JsonNode? values)
    {
        if (values is not JsonArray list) return [];
        return list.Select(v => v is JsonObject o ? CleanQuestion(o["label"].AsString() ?? o["name"].AsString() ?? "") : CleanQuestion(v.AsString() ?? ""))
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static JsonNode? ExtractJson(string html, string key)
    {
        var needle = "\"" + key + "\":";
        var idx = html.IndexOf(needle, StringComparison.Ordinal);
        if (idx < 0) return null;
        var i = idx + needle.Length;
        while (i < html.Length && char.IsWhiteSpace(html[i])) i++;
        if (i >= html.Length) return null;
        var open = html[i];
        if (open is not ('[' or '{')) return null;
        var depth = 0;
        var inStr = false;
        var esc = false;
        for (var j = i; j < html.Length; j++)
        {
            var c = html[j];
            if (inStr)
            {
                if (esc) { esc = false; continue; }
                if (c == '\\') { esc = true; continue; }
                if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') { inStr = true; continue; }
            if (c is '[' or '{') depth++;
            if (c is ']' or '}')
            {
                depth--;
                if (depth == 0)
                {
                    try { return JsonUtil.ParseNode(html[i..(j + 1)]); }
                    catch (System.Text.Json.JsonException) { return null; }
                }
            }
        }
        return null;
    }

    internal static bool IsPrivacyConsent(string question, string? context = null)
    {
        var label = question ?? "";
        if (HardLegalAttestation.IsMatch(label) && !PrivacyConsentText.IsMatch(label)) return false;
        if (PrivacyConsentText.IsMatch(label)) return true;
        var trimmed = label.Trim();
        if (trimmed.Length == 0) return PrivacyConsentText.IsMatch(context ?? "");
        var combined = $"{trimmed} {context}";
        if ((trimmed.Length < 24 || ShortConsentLabel.IsMatch(trimmed) || GenericConsentLabel.IsMatch(trimmed))
            && PrivacyConsentText.IsMatch(combined)
            && !HardLegalAttestation.IsMatch(trimmed))
            return true;
        return false;
    }

    internal static bool IsLegal(string question, IReadOnlyList<string> options, string? context = null) =>
        !IsPrivacyConsent(question, context)
        && (LegalText.IsMatch(question) || LegalText.IsMatch(context ?? "") || options.Any(o => o.Equals("Acknowledge", StringComparison.OrdinalIgnoreCase)));

    internal static string CleanQuestion(string text)
    {
        var decoded = WebUtility.HtmlDecode(Tags.Replace(text ?? "", " "));
        decoded = Spaces.Replace(decoded, " ").Trim();
        decoded = RequiredMark.Replace(decoded, "").Trim();
        return decoded.Trim('*', ' ', '\n', '\r', '\t');
    }

    private static string[] Strings(JsonNode? list) =>
        (list as JsonArray)?.Select(x => CleanQuestion(x.AsString() ?? "")).Where(x => x.Length > 0).ToArray() ?? [];
}
