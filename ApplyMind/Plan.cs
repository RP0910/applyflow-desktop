using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.ApplyMind;

internal sealed record PlannedRecord(
    string Id, string SourceAnswerId, string PatternId, string OriginalQuestion, string NormalizedQuestion, string Category,
    string QuestionType, string OptionsJson, string Answer, string? CatalogId, string AnsweredAt, int? FreshnessDays);

internal sealed record PlannedProposal(
    string Id, string FactKey, string Kind, string Label, string? Country, string SourceAnswerId, string Question, string Value, int? FreshnessDays);

internal sealed record MigrationPlan(List<PlannedRecord> Records, List<PlannedProposal> Proposals);

/// <summary>
/// Decides how saved screening answers become ApplyMind records and which of them are proposed as profile facts.
/// Ported from src/services/applymind/plan.ts.
/// </summary>
internal static class Plan
{
    private const double CatalogAttach = 0.85;
    private const double Cluster = 0.72;
    private const double FactSimilarity = 0.72;
    private const int FreshnessDays = 90;

    private sealed record FactRule(string Key, string Kind, string Label, string? Country = null, int? Freshness = null);

    private static readonly Dictionary<string, FactRule> FactRules = new()
    {
        ["work_auth_us"] = new("work_authorization.US", "work_authorization", "Legally authorized to work in the United States", "US"),
        ["sponsorship"] = new("sponsorship.US", "sponsorship", "Will require visa sponsorship", "US"),
        ["age_18"] = new("age.at_least_18", "age_at_least_18", "At least 18 years of age"),
        ["export_control"] = new("export_control.us_person", "us_person", "U.S. person for export control"),
        ["remote_location"] = new("location.current", "location", "Current location"),
        ["salary_expectation"] = new("compensation.expectation", "salary_expectation", "Salary expectation", null, FreshnessDays),
        ["current_salary"] = new("compensation.current", "salary_current", "Current or most recent compensation", null, FreshnessDays),
        ["start_date"] = new("availability.start", "availability", "When you can start", null, FreshnessDays),
        ["criminal"] = new("background.felony_conviction", "criminal_conviction", "Felony conviction"),
        ["background_check"] = new("background.check_consent", "background_check_consent", "Consent to a background check"),
        ["clearance"] = new("clearance.level", "security_clearance", "Security clearance"),
        ["degree"] = new("education.highest", "education_level", "Highest level of education"),
        ["linkedin"] = new("links.linkedin", "linkedin", "LinkedIn profile URL"),
        ["portfolio"] = new("links.portfolio", "portfolio", "Portfolio or personal site"),
        ["gender"] = new("eeo.gender", "gender", "Gender"),
        ["race"] = new("eeo.race_ethnicity", "race_ethnicity", "Race / ethnicity"),
        ["veteran"] = new("eeo.veteran", "veteran_status", "Veteran status"),
        ["disability"] = new("eeo.disability", "disability_status", "Disability status"),
        ["pronouns"] = new("eeo.pronouns", "pronouns", "Pronouns"),
        ["preferred_name"] = new("identity.preferred_name", "preferred_name", "Preferred name"),
        ["sms_consent"] = new("consent.sms", "sms_consent", "Consent to SMS about an application"),
        ["contact_employer"] = new("employment.contact_current", "contact_current_employer", "May contact current employer", null, FreshnessDays),
        ["non_compete"] = new("employment.non_compete", "non_compete", "Subject to a non-compete", null, FreshnessDays),
    };

    /// <summary>The answer depends on the job, the dates or a legal text, so it is never proposed as a fact about the person.</summary>
    private static readonly HashSet<string> NotAFact =
    [
        "relocate", "onsite_hybrid", "travel", "years_total", "years_relevant", "previous_employee",
        "relative", "why_us", "hear_about", "referral_name", "privacy_consent", "truthful",
    ];

    private sealed record Answer(string Id, string Category, string Question, string Text, string? CatalogId, string Control, string[] Options, string ApprovedAt);

    public static MigrationPlan Migration(JsonArray approvedAnswers, string now)
    {
        var answers = approvedAnswers.OfType<JsonObject>().Select(Read).Where(a => a.Id.Length > 0).ToList();
        var resolved = answers.Select(a => ResolveCatalog(a)).ToList();
        var patterns = AssignPatterns(answers, resolved);
        var records = new List<PlannedRecord>();
        var draft = new List<PlannedProposal>();

        for (var i = 0; i < answers.Count; i++)
        {
            var a = answers[i];
            var catalog = resolved[i]?.Question;
            var catalogId = catalog?.Id ?? a.CatalogId;
            var question = a.Question.Trim();
            if (question.Length == 0) question = catalog?.Prompt ?? "Saved answer";
            var answeredAt = a.ApprovedAt.Length > 0 ? a.ApprovedAt : now;
            records.Add(new PlannedRecord(
                $"kr_{a.Id}", a.Id, patterns.GetValueOrDefault(a.Id) ?? $"pattern:{a.Id}", question, Questions.Canonicalize(question), a.Category,
                Questions.QuestionTypeOf(a.Category, a.Control, a.Text, a.Options, question),
                JsonUtil.Stringify(a.Options.Length > 0 ? a.Options : catalog?.Options ?? []),
                a.Text, catalogId, answeredAt, FreshnessFor(catalogId, a.Category)));

            if (a.Text.Trim().Length == 0 || StrictCatalog(a) is not { } fact || NotAFact.Contains(fact.Id) || !FactRules.TryGetValue(fact.Id, out var rule)) continue;
            var value = fact.Options.Length > 0 ? Questions.MatchOption(fact.Options, a.Text) : a.Text.Trim();
            if (string.IsNullOrEmpty(value)) continue;
            draft.Add(new PlannedProposal($"fp_{rule.Key}", rule.Key, rule.Kind, rule.Label, rule.Country, a.Id, question, value, rule.Freshness));
        }

        // Two saved answers that disagree are not a fact. Neither is proposed.
        var proposals = draft.GroupBy(p => p.FactKey)
            .Where(g => g.Select(p => Regex.Replace(p.Value.Trim().ToLowerInvariant(), @"\s+", " ")).Distinct().Count() == 1)
            .Select(g => g.First())
            .ToList();
        return new MigrationPlan(records, proposals);
    }

    private static Answer Read(JsonObject a) => new(
        a["id"].AsString() ?? "",
        a["category"].AsString() ?? "general",
        a["questionPattern"].AsString() ?? "",
        a["answer"].AsString() ?? "",
        a["catalogId"].AsString() is { Length: > 0 } id ? id : null,
        a["control"].AsString() ?? "text",
        (a["options"] as JsonArray)?.Select(o => o.AsString() ?? "").ToArray() ?? [],
        a["approvedAt"].AsString() ?? "");

    private static int? FreshnessFor(string? catalogId, string category)
    {
        if (catalogId != null && FactRules.TryGetValue(catalogId, out var rule) && rule.Freshness != null) return rule.Freshness;
        return category == "salary" || catalogId == "start_date" ? FreshnessDays : null;
    }

    /// <summary>The catalogue question this answer belongs to. Not confident when two questions fit almost equally well.</summary>
    private static (CatalogQuestion Question, bool Confident)? ResolveCatalog(Answer a)
    {
        if (a.CatalogId != null) return Catalog.Find(a.CatalogId) is { } known ? (known, true) : null;
        CatalogQuestion? best = null;
        var bestScore = 0d;
        var ranked = new List<(CatalogQuestion Question, double Score)>();
        foreach (var question in Catalog.Questions)
        {
            var score = Questions.ScoreAgainstPatterns(a.Question, [question.Prompt, .. question.Aliases]);
            ranked.Add((question, score));
            if (score >= CatalogAttach && (best is null || score > bestScore)) (best, bestScore) = (question, score);
        }
        if (best is null) return null;
        var close = ranked.Any(r => r.Question.Id != best.Id && r.Score >= bestScore - 0.05 && r.Score >= CatalogAttach);
        return (best, !close);
    }

    /// <summary>Stricter than ResolveCatalog: only a clear match may become a fact.</summary>
    private static CatalogQuestion? StrictCatalog(Answer a)
    {
        if (a.CatalogId != null) return Catalog.Find(a.CatalogId);
        var text = a.Question.Trim();
        if (text.Length is < 3 or > 220) return null;
        var ranked = Catalog.Questions
            .Select(q => (Question: q, Score: q.Aliases.Append(q.Prompt).Max(p => Questions.QuestionSimilarity(text, p))))
            .OrderByDescending(r => r.Score)
            .ToList();
        var best = ranked[0];
        if (best.Score < FactSimilarity) return null;
        if (ranked[1].Score >= FactSimilarity && ranked[1].Score >= best.Score - 0.05) return null;
        if (best.Question.Id == "veteran" && text.Contains("spouse", StringComparison.OrdinalIgnoreCase)) return null;
        return best.Question;
    }

    /// <summary>Answers to the same question share a pattern, so training can learn from different wordings of it.</summary>
    private static Dictionary<string, string> AssignPatterns(List<Answer> answers, List<(CatalogQuestion Question, bool Confident)?> resolved)
    {
        var result = new Dictionary<string, string>();
        var groups = new List<(string Id, string Category, List<string> Exemplars)>();
        var order = Enumerable.Range(0, answers.Count)
            .OrderBy(i => answers[i].ApprovedAt, StringComparer.InvariantCulture)
            .ThenBy(i => answers[i].Id, StringComparer.InvariantCulture);
        foreach (var i in order)
        {
            var a = answers[i];
            if (resolved[i] is { Confident: true } match)
            {
                result[a.Id] = $"catalog:{match.Question.Id}";
                continue;
            }
            var at = groups.FindIndex(g => g.Category == a.Category && g.Exemplars.Any(e => Questions.ScoreAgainstPatterns(a.Question, [e]) >= Cluster));
            if (at < 0)
            {
                at = groups.Count;
                groups.Add(($"pattern:{a.Id}", a.Category, []));
            }
            if (a.Question.Trim().Length > 0) groups[at].Exemplars.Add(a.Question);
            result[a.Id] = groups[at].Id;
        }
        return result;
    }
}
