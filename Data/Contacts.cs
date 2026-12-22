using System.Text.RegularExpressions;

namespace ApplyFlow.Desktop.Data;

internal static class Contacts
{
    // [0-9] instead of \d: .NET's \d also matches other scripts' digits, JavaScript's does not.
    private const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly Regex EmailRe = new(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", Flags);
    private static readonly Regex PhoneRe = new(@"(?:\+?1[\s.-]?)?\(?\b([2-9][0-9]{2})\)?[\s.-]?([2-9][0-9]{2})[\s.-]?([0-9]{4})\b(?:\s*(?:x|ext\.?|extension)\s*([0-9]{1,6}))?", Flags);
    private static readonly Regex ExtensionRe = new(@"(?:x|ext\.?|extension|#)\s*([0-9]{1,6})\s*$", Flags);
    private static readonly Regex TrailingExtensionRe = new(@"\s*(?:x|ext\.?|extension|#)\s*[0-9]{1,6}\s*$", Flags);
    private static readonly Regex PhoneContextRe = new(@"(phone|call|tel|mobile|cell|text|reach)\W*\s*(me|us|at)?\W*$", Flags);
    private static readonly Regex ImageRe = new(@"\.(png|jpe?g|gif|svg)$", Flags);

    public static string Digits(string text) => new(text.Where(char.IsAsciiDigit).ToArray());

    public static string PhoneDigits(string phone)
    {
        var d = Digits(TrailingExtensionRe.Replace(phone, ""));
        return d.Length > 10 ? d[^10..] : d;
    }

    public static string FormatPhone(string phone)
    {
        var d = PhoneDigits(phone);
        if (d.Length != 10) return phone.Trim();
        var ext = ExtensionRe.Match(phone.Trim());
        var formatted = $"({d[..3]}) {d[3..6]}-{d[6..]}";
        return ext.Success ? $"{formatted} x{ext.Groups[1].Value}" : formatted;
    }

    public static (List<string> Phones, List<string> Emails) Extract(string text)
    {
        var emails = new List<string>();
        foreach (Match m in EmailRe.Matches(text))
        {
            var e = m.Value.TrimEnd('.', ',', ';', ':').ToLowerInvariant();
            if (!ImageRe.IsMatch(e) && !emails.Contains(e)) emails.Add(e);
        }

        var phones = new List<string>();
        var seen = new HashSet<string>();
        foreach (Match m in PhoneRe.Matches(text))
        {
            var before = text[Math.Max(0, m.Index - 2)..m.Index];
            var context = text[Math.Max(0, m.Index - 18)..m.Index];
            if (before.Any(c => c == '$' || char.IsAsciiDigit(c))) continue;
            if (Regex.IsMatch(m.Value.Trim(), @"^\+?[0-9]+$") && !PhoneContextRe.IsMatch(context)) continue;
            var digits = $"{m.Groups[1].Value}{m.Groups[2].Value}{m.Groups[3].Value}";
            if (digits.All(c => c == digits[0])) continue;
            if (seen.Add(digits)) phones.Add($"{FormatPhone(digits)}{(m.Groups[4].Success ? $" x{m.Groups[4].Value}" : "")}");
        }
        return (phones, emails);
    }
}
