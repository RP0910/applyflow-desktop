using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Data;

internal static class Address
{
    public static string FormatLocationLine(JsonObject p)
    {
        var cityState = string.Join(", ", new[] { Str(p, "city"), Str(p, "state") }.Where(s => s.Length > 0));
        var withZip = string.Join(" ", new[] { cityState, Str(p, "postalCode") }.Where(s => s.Length > 0)).Trim();
        if (withZip.Length == 0) return Str(p, "location");
        var country = Str(p, "country");
        return country.Length > 0 && !Regex.IsMatch(country, @"^(us|usa|united states)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            ? $"{withZip}, {country}"
            : withZip;
    }

    public static JsonObject WithSyncedLocation(JsonObject profile)
    {
        var line = FormatLocationLine(profile);
        if (line.Length > 0 && line != profile["location"].AsString()) profile["location"] = line;
        return profile;
    }

    private static string Str(JsonObject o, string key) => o[key].AsString()?.Trim() ?? "";
}
