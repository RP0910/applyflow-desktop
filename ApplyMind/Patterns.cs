using System.Security.Cryptography;
using System.Text;

namespace ApplyFlow.Desktop.ApplyMind;

internal static class Patterns
{
    public const double Cluster = 0.86;

    private static readonly HashSet<string> FamilyStop =
    [
        "the", "you", "your", "are", "for", "and", "this", "that", "with", "have", "any", "please", "will", "can",
        "what", "our", "job", "position", "role", "a", "an", "of", "to", "in", "on", "or", "is", "do",
        "does", "did", "be", "been", "being", "at", "by", "from", "as", "if", "we", "they", "their", "about",
    ];

    public sealed record Item(string Id, string Category, string Question, string Normalized, string QuestionType);

    public static Dictionary<string, string> Assign(IReadOnlyList<Item> items)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var groups = new List<(string Id, string Category, string QuestionType, List<string> Exemplars)>();
        foreach (var item in items.OrderBy(i => i.Normalized, StringComparer.Ordinal).ThenBy(i => i.Id, StringComparer.Ordinal))
            result[item.Id] = Resolve(item.Question, item.Category, item.QuestionType, groups);
        return result;
    }

    public static string Resolve(string question, string category, string questionType, IEnumerable<(string PatternId, string Category, string Question)> existing)
    {
        var groups = existing
            .GroupBy(e => e.PatternId, StringComparer.Ordinal)
            .Select(g => (g.Key, g.First().Category, "", g.Select(x => x.Question).Distinct(StringComparer.Ordinal).ToList()))
            .ToList();
        return Resolve(question, category, questionType, groups);
    }

    private static string Resolve(string question, string category, string questionType, List<(string Id, string Category, string QuestionType, List<string> Exemplars)> groups)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        if (questionType == "long_form")
            return "long:" + Sha(normalized)[..24];

        var catalog = Catalog.MatchPattern(question);
        if (catalog != null) return "catalog:" + catalog.Id;

        var at = groups.FindIndex(g =>
            SameFamily(g.Category, category)
            && (g.QuestionType.Length == 0 || g.QuestionType == questionType || g.QuestionType == "short_text" || questionType == "short_text")
            && g.Exemplars.Any(exemplar => SameQuestion(question, exemplar)));
        if (at >= 0)
        {
            groups[at].Exemplars.Add(question);
            return groups[at].Id;
        }

        var id = "pattern:" + Sha(normalized.Length > 0 ? normalized : question.Trim())[..24];
        groups.Add((id, category, questionType, [question]));
        return id;
    }

    private static bool SameFamily(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal)
        || (left == "general" && right == "general");

    internal static bool SameQuestion(string left, string right)
    {
        var a = FamilyWords(left);
        var b = FamilyWords(right);
        if (a.Count == 0 || b.Count == 0) return false;
        if (Math.Min(a.Count, b.Count) <= 1 && Math.Max(a.Count, b.Count) > 1) return false;
        var inter = a.Count(b.Contains);
        var jaccard = (double)inter / (a.Count + b.Count - inter);
        return jaccard >= 0.72 && Questions.QuestionSimilarity(left, right) >= Cluster;
    }

    internal static int FamilyWordCount(string text) => FamilyWords(text).Count;

    private static HashSet<string> FamilyWords(string text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in Questions.Canonicalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var word = Stem(raw);
            if (word.Length <= 1 || FamilyStop.Contains(raw) || FamilyStop.Contains(word)) continue;
            words.Add(word);
        }
        return words;
    }

    private static string Stem(string w)
    {
        if (w.Contains('_') || w.Length <= 3) return w;
        if (w.EndsWith("ies", StringComparison.Ordinal) && w.Length > 5) return w[..^3] + "y";
        if (w.EndsWith("ing", StringComparison.Ordinal) && w.Length > 5) return w[..^3];
        if (w.EndsWith("ed", StringComparison.Ordinal) && w.Length > 4) return w[..^2];
        if (w.EndsWith("es", StringComparison.Ordinal) && w.Length > 4) return w[..^2];
        if (w.EndsWith("s", StringComparison.Ordinal) && w.Length > 4 && !w.EndsWith("ss", StringComparison.Ordinal)) return w[..^1];
        return w;
    }

    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
