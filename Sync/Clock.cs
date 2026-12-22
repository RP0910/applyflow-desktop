using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Sync;

internal static class Clock
{
    public static readonly string[] AppFields =
    [
        "jobKey", "jobId", "jobUrl", "title", "company", "location", "remoteStatus", "technologies", "salary", "stage",
        "matchScore", "tailoredScore", "resumeVersion", "coverLetterVersion", "resumeFileName", "coverLetterFileName",
        "keywords", "missingQualifications", "datePrepared", "dateApplied", "followUpDate", "folderPath",
    ];

    public static JsonObject Empty() => new() { ["fields"] = new JsonObject(), ["removedNotes"] = new JsonObject() };

    public static JsonObject? Parse(object? raw)
    {
        JsonNode? v = raw switch
        {
            null => null,
            JsonNode n => n,
            string s when string.IsNullOrEmpty(s) => null,
            string s => TryParse(s),
            _ => null,
        };
        if (v is not JsonObject o) return null;
        var fields = StringMap(o["fields"]);
        foreach (var k in fields.Select(p => p.Key).ToList())
            if (!AppFields.Contains(k)) fields.Remove(k);
        return new JsonObject { ["fields"] = fields, ["removedNotes"] = StringMap(o["removedNotes"]) };
    }

    public static bool Same(JsonNode? a, JsonNode? b) => Canon.Stringify(a) == Canon.Stringify(b);

    public static JsonObject StampChanges(JsonObject? clock, JsonObject? prev, JsonObject next, string at)
    {
        var parsed = clock ?? Empty();
        var fields = (parsed["fields"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
        var removed = (parsed["removedNotes"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
        foreach (var f in AppFields)
        {
            if (prev is null || !Same(prev[f], next[f])) fields[f] = at;
        }
        if (prev?["notes"] is JsonArray prevNotes && next["notes"] is JsonArray nextNotes)
        {
            var keep = new HashSet<string>(nextNotes.Select(n => n?["id"]?.ToString() ?? ""));
            foreach (var n in prevNotes)
            {
                var id = n?["id"]?.ToString();
                if (!string.IsNullOrEmpty(id) && !keep.Contains(id)) removed[id] = at;
            }
        }
        return new JsonObject { ["fields"] = fields, ["removedNotes"] = removed };
    }

    private static JsonNode? TryParse(string s)
    {
        try { return JsonUtil.ParseNode(s); }
        catch { return null; }
    }

    private static JsonObject StringMap(JsonNode? v)
    {
        var o = new JsonObject();
        if (v is not JsonObject src) return o;
        foreach (var (k, t) in src)
            if (t is JsonValue val && val.TryGetValue<string>(out var s)) o[k] = s;
        return o;
    }
}

/// <summary>
/// JSON text with sorted keys, character for character what JavaScript's JSON.stringify writes. Checksums and
/// tie-breaks are made from it, so both apps must produce the same text for the same data.
/// </summary>
internal static class Canon
{
    public static string Stringify(JsonNode? node) => Write(Sort(node));

    public static JsonNode? Sort(JsonNode? node)
    {
        if (node is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var item in arr) outArr.Add(Sort(item));
            return outArr;
        }
        if (node is JsonObject obj)
        {
            var outObj = new JsonObject();
            foreach (var key in obj.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))
                outObj[key] = Sort(obj[key]);
            return outObj;
        }
        return node?.DeepClone();
    }

    public static string Write(JsonNode? node)
    {
        if (node is null) return "null";
        if (node is JsonArray arr) return "[" + string.Join(",", arr.Select(Write)) + "]";
        if (node is JsonObject obj)
            return "{" + string.Join(",", obj.Select(p => Escape(p.Key) + ":" + Write(p.Value))) + "}";
        if (node is JsonValue v)
        {
            if (node.GetValueKind() == JsonValueKind.String)
            {
                try { return Escape(v.GetValue<string>()); }
                // Half an emoji from the other app. Its own text is already what JSON.stringify wrote.
                catch (InvalidOperationException) { return v.GetValue<JsonElement>().GetRawText(); }
            }
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (node.GetValueKind() == JsonValueKind.Number) return Number(double.Parse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture));
        }
        return node.ToJsonString();
    }

    /// <summary>Number formatting from the ECMAScript specification: 0.1, 1e-7, 1e+21.</summary>
    private static string Number(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
        if (d == 0) return "0";
        var parts = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture).Split('E');
        var dot = parts[0].IndexOf('.');
        var all = parts[0].Replace(".", "");
        var digits = all.TrimStart('0');
        // Where the decimal point falls, counted from the first digit that is not zero.
        var point = (dot < 0 ? all.Length : dot) - (all.Length - digits.Length) + (parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0);
        digits = digits.TrimEnd('0');
        string body;
        if (point is > 0 and <= 21)
            body = digits.Length <= point ? digits.PadRight(point, '0') : $"{digits[..point]}.{digits[point..]}";
        else if (point is > -6 and <= 0)
            body = "0." + new string('0', -point) + digits;
        else
            body = $"{digits[..1]}{(digits.Length > 1 ? "." + digits[1..] : "")}e{(point < 1 ? '-' : '+')}{Math.Abs(point - 1)}";
        return d < 0 ? "-" + body : body;
    }

    private static string Escape(string s)
    {
        var sb = new StringBuilder("\"");
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (char.IsHighSurrogate(ch) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                sb.Append(ch).Append(s[++i]);
                continue;
            }
            sb.Append(ch switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\b' => "\\b",
                '\f' => "\\f",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                // A question cut in the middle of an emoji ends in half a character. JavaScript writes that half as an escape.
                _ when ch < 0x20 || char.IsSurrogate(ch) => $"\\u{(int)ch:x4}",
                _ => ch.ToString(),
            });
        }
        return sb.Append('"').ToString();
    }
}
