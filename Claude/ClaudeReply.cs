using System.Text.Json;
using System.Text.RegularExpressions;

namespace ApplyFlow.Desktop.Claude;

internal static class ClaudeReply
{
    private static readonly Regex Markers = new("\"company_name\"|\"companies\"|\"roles\"|\"experience\"|\"contact\"|\"summary\"|\"application_answer\"|\"answers\"", RegexOptions.Compiled);
    private static readonly Regex Fence = new("```(?:json)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private const string Curly = "“”„‟″‶＂";

    public static string Flat(string text) => Spaces.Replace(text, " ").Trim();

    public static string Body(string assistant, string prompt)
    {
        var text = Flat(assistant);
        var src = Flat(prompt);
        if (text.Length < 24) return "";
        if (src.Length == 0) return text;
        if (src.Contains(text, StringComparison.Ordinal)) return "";
        if (!text.StartsWith(src, StringComparison.Ordinal)) return text;
        var rest = text[src.Length..].Trim();
        return rest.Length >= 24 ? rest : "";
    }

    public static string? ExtractJson(string body)
    {
        var cleaned = Fence.Replace(body, "");
        var depth = 0;
        var start = -1;
        var inString = false;
        var escaped = false;
        string? last = null;
        for (var i = 0; i < cleaned.Length; i++)
        {
            var ch = cleaned[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') inString = true;
            else if (ch == '{')
            {
                if (depth++ == 0) start = i;
            }
            else if (ch == '}' && depth > 0 && --depth == 0)
            {
                var slice = cleaned[start..(i + 1)];
                if (Markers.IsMatch(slice)) last = slice;
            }
        }
        return last;
    }

    public static string StraightenQuotes(string text)
    {
        var result = text.ToCharArray();
        for (var i = 0; i < result.Length; i++)
        {
            if (!Curly.Contains(text[i])) continue;
            var p = i - 1;
            while (p >= 0 && char.IsWhiteSpace(text[p])) p--;
            var n = i + 1;
            while (n < text.Length && char.IsWhiteSpace(text[n])) n++;
            if ((p >= 0 && "{[,:".Contains(text[p])) || (n < text.Length && ":,}]".Contains(text[n]))) result[i] = '"';
        }
        return new string(result);
    }

    public static bool Parses(string json)
    {
        try
        {
            using var _ = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string? ParseJson(string assistant, string prompt)
    {
        var trimmed = assistant.Trim();
        if (trimmed.Length == 0) return null;
        List<string> candidates = [Body(assistant, prompt), trimmed, .. Fence.Split(trimmed).Select(p => p.Trim())];
        foreach (var candidate in candidates)
            if (candidate.Length > 0 && ExtractJson(candidate) is { } json && !FromPrompt(json, prompt)) return json;
        if (!trimmed.Any(Curly.Contains)) return null;
        foreach (var candidate in candidates)
            if (candidate.Length > 0 && ExtractJson(StraightenQuotes(candidate)) is { } json && Parses(json) && !FromPrompt(json, prompt)) return json;
        return null;
    }

    private static bool FromPrompt(string json, string prompt)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(prompt)) return false;
        return Flat(prompt).Contains(Flat(json), StringComparison.Ordinal);
    }
}
