using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ApplyFlow.Desktop.Host;

internal static class JsonUtil
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        // Same text as JSON.stringify in the Electron app, so both apps read and search the same database.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Stringify(object? value) => JsonSerializer.Serialize(value, Options);

    /// <summary>JSON text for storage and messages. Use this instead of ToJsonString(), which escapes every non-ASCII letter.</summary>
    public static string ToJson(this JsonNode? node) => node is null ? "null" : node.ToJsonString(Options);

    public static JsonNode? ParseNode(string? json) => string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(WellFormed(json));

    /// <summary>
    /// JavaScript may cut a text in the middle of an emoji and write the remaining half as \ud83d. System.Text.Json accepts
    /// that while parsing and throws later, when the value is read. The half character becomes U+FFFD instead.
    /// </summary>
    public static string WellFormed(string json)
    {
        if (!json.Contains("\\ud", StringComparison.OrdinalIgnoreCase)) return json;
        var sb = new StringBuilder(json.Length);
        for (var i = 0; i < json.Length; i++)
        {
            if (json[i] != '\\' || i + 1 >= json.Length)
            {
                sb.Append(json[i]);
                continue;
            }
            var unit = CodeUnit(json, i);
            if (char.IsHighSurrogate(unit) && char.IsLowSurrogate(CodeUnit(json, i + 6))) sb.Append(json, i, 12);
            else if (char.IsSurrogate(unit)) sb.Append("\\ufffd");
            else sb.Append(json, i, 2);
            i += char.IsHighSurrogate(unit) && char.IsLowSurrogate(CodeUnit(json, i + 6)) ? 11 : char.IsSurrogate(unit) ? 5 : 1;
        }
        return sb.ToString();
    }

    private static char CodeUnit(string json, int at) =>
        at + 6 <= json.Length && json[at] == '\\' && json[at + 1] == 'u'
        && ushort.TryParse(json.AsSpan(at + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unit) ? (char)unit : '\0';

    /// <summary>A detached copy that later changes to <paramref name="node"/> cannot affect.</summary>
    public static object? ToPlain(JsonNode? node) => node is null ? null : JsonSerializer.SerializeToElement(node, Options);

    /// <summary>The value as a string, or null when it is missing or not a string (like typeof v === 'string').</summary>
    public static string? AsString(this JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool? AsBool(this JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static double? AsNumber(this JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    public static int AsInt(this JsonNode? node, int fallback = 0) => node.AsNumber() is { } d && Math.Abs(d) <= int.MaxValue ? (int)d : fallback;

    /// <summary>The same text as JavaScript's Date.toISOString(): three decimals, always UTC, never the user's calendar.</summary>
    public static string Iso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static string Now() => Iso(DateTime.UtcNow);

    public static string Rid(string prefix) =>
        $"{prefix}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():x}{Random.Shared.Next(0, int.MaxValue):x}";
}
