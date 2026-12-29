using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace ApplyFlow.Desktop.ApplyMind;

internal static class Questions
{
    private static readonly string[][] SynonymGroups =
    [
        ["hear about", "learn about", "find out about", "find about", "come across", "know about"],
        ["this job", "this role", "this position", "this opportunity", "this opening", "us"],
        ["visa sponsorship", "sponsorship for employment", "immigration sponsorship", "require sponsorship", "need sponsorship", "h-1b sponsorship", "employment visa status"],
        ["authorized to work", "legally authorized", "eligible to work", "right to work", "work authorization", "legally eligible", "legally permitted"],
        ["united states", "u.s.", "u.s.a.", "usa", "us"],
        ["relocate", "relocation", "willing to move", "open to relocation"],
        ["on-site", "onsite", "in office", "in-office", "work on site", "three days per week", "us office three days"],
        ["salary expectations", "expected salary", "desired salary", "desired compensation", "compensation expectations", "pay expectation", "desired pay", "base salary expectation", "base salary"],
        ["start date", "available to start", "earliest start", "when can you start", "when can you start a new role", "notice period"],
        ["years of experience", "years experience", "how many years", "yrs of experience", "years of professional experience"],
        ["previously employed", "former employee", "worked for this company", "previously worked", "ever been employed"],
        ["security clearance", "clearance level", "active clearance"],
        ["criminal", "convicted", "conviction", "felony", "background check"],
        ["veteran status", "protected veteran", "military service", "armed forces"],
        ["disability", "disability status", "reasonable accommodation"],
        ["gender", "gender identity", "sex"],
        ["race", "ethnicity", "racial ethnic", "racial/ethnic"],
        ["sexual orientation", "sexual orientation identity"],
        ["how did you", "where did you", "how do you"],
        ["referred by", "referral name", "who referred"],
    ];

    private static readonly HashSet<string> Stop =
    [
        "the", "you", "your", "are", "for", "and", "this", "that", "with", "have", "any", "please", "will", "can",
        "what", "our", "job", "position", "role", "company", "a", "an", "of", "to", "in", "on", "or", "is", "do",
        "does", "did", "be", "been", "being", "at", "by", "from", "as", "if", "we", "they", "their", "about",
    ];

    private static readonly HashSet<string> TokenStop =
    [
        .. ("a an and are as at be by for from has have in is it its of on or our that the this to with will you your we they their who what when where which while within " +
            "without into over under per via using use including include etc senior junior lead principal staff sr jr ii iii iv i").Split(' '),
    ];

    private static readonly (Regex Phrase, string Replacement)[] Synonyms = SynonymGroups
        .SelectMany(group => group.Select(phrase => (
            new Regex(@"\b" + Regex.Escape(phrase).Replace(@"\ ", @"\s+") + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
            " " + group[0].Replace(' ', '_') + " ")))
        .ToArray();

    private static readonly Regex NotWording = new(@"[^a-z0-9+#./\- ]+", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex YesNo = new(@"^(yes|no|y|n|prefer not to say)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AsksForText = new(@"describe|explain|tell us about|walk us through", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Numeric = new(@"^-?[0-9]+(\.[0-9]+)?$", RegexOptions.Compiled);
    private static readonly Regex HearAboutUs = new(@"\b(?:hear|learn|find(?:\s+out)?|know)\s+about\s+(?:us|this(?:\s+job|\s+role|\s+position|\s+opportunity|\s+opening)?|the(?:\s+job|\s+role|\s+position|\s+opportunity)?|[a-z0-9][a-z0-9.&'-]{1,40})\b|\bcome\s+across\s+us\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SexualOrientation = new(@"\bsexual orientation\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private sealed record Parsed(string Canonical, List<string> Words, HashSet<string> WordSet, HashSet<string> Tokens);

    private const int CacheLimit = 8000;
    private static readonly ConcurrentDictionary<string, Parsed> Cache = new(StringComparer.Ordinal);

    private static Parsed Parse(string text)
    {
        if (Cache.TryGetValue(text, out var hit)) return hit;
        var canonical = BuildCanonical(text);
        var words = canonical.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(LightStem).Where(w => w.Length > 2 && !Stop.Contains(w)).Distinct().ToList();
        var parsed = new Parsed(canonical, words, [.. words], [.. Tokens(canonical)]);
        if (Cache.Count >= CacheLimit) Cache.Clear();
        Cache[text] = parsed;
        return parsed;
    }

    public static string Canonicalize(string text) => Parse(text).Canonical;

    public static List<string> QuestionWords(string text) => Parse(text).Words;

    public static double QuestionSimilarity(string a, string b)
    {
        var pa = Parse(a);
        var pb = Parse(b);
        if (pa.Words.Count == 0 || pb.Words.Count == 0) return 0;
        var inter = pa.WordSet.Count(pb.WordSet.Contains);
        var jaccard = (double)inter / (pa.WordSet.Count + pb.WordSet.Count - inter);
        var overlap = (double)inter / Math.Max(pa.WordSet.Count, pb.WordSet.Count);
        return Math.Max(jaccard, Math.Max(overlap * 0.95, Jaccard(pa.Tokens, pb.Tokens)));
    }

    public static double ScoreAgainstPatterns(string fieldText, IEnumerable<string> patterns)
    {
        var text = fieldText.Trim();
        if (text.Length == 0) return 0;
        var field = Parse(text);
        var best = 0d;
        foreach (var raw in patterns)
        {
            var pattern = raw.Trim();
            if (pattern.Length == 0) continue;
            var words = Parse(pattern).Words;
            if (words.Count == 0)
            {
                best = Math.Max(best, 0.78);
                continue;
            }
            if (words.All(field.WordSet.Contains)) return 1;
            var overlap = field.Words.Count > 0 ? (double)words.Count(field.WordSet.Contains) / Math.Max(words.Count, field.Words.Count) : 0;
            best = Math.Max(best, Math.Max(overlap, QuestionSimilarity(pattern, text)));
        }
        return best;
    }

    public static string? MatchOption(IReadOnlyList<string> options, string value)
    {
        var v = value.Trim().ToLowerInvariant();
        if (v.Length == 0) return null;
        var exact = options.FirstOrDefault(o => o.Trim().ToLowerInvariant() == v);
        if (exact != null) return exact;
        var unitedStates = MatchUnitedStatesOption(options, value);
        if (unitedStates != null || IsUnitedStatesQuery(value)) return unitedStates;
        var state = MatchStateOption(options, value);
        if (state != null) return state;
        var contains = options.Where(o =>
        {
            var lower = o.Trim().ToLowerInvariant();
            if (IsUnitedStatesTerritory(o) && !IsUnitedStatesTerritory(value)) return false;
            return lower.Contains(v, StringComparison.Ordinal) || v.Contains(lower, StringComparison.Ordinal);
        }).ToList();
        if (contains.Count == 1) return contains[0];
        var dottedSkip = options.FirstOrDefault(o => o.Trim().Equals(value.Trim() + ".com", StringComparison.OrdinalIgnoreCase));
        if (dottedSkip != null) return dottedSkip;
        if (contains.Count > 1) return null;
        string? bestState = null;
        var bestStateScore = 0d;
        var wantedState = Tokens(value).ToHashSet();
        foreach (var option in options)
        {
            if (IsUnitedStatesTerritory(option) && !IsUnitedStatesTerritory(value)) continue;
            var have = Tokens(option).ToHashSet();
            if (have.Count == 0 || wantedState.Count == 0) continue;
            var inter = wantedState.Count(have.Contains);
            var score = Math.Max((double)inter / Math.Min(wantedState.Count, have.Count), (double)inter / (wantedState.Count + have.Count - inter));
            if (score >= 0.55 && (bestState is null || score > bestStateScore)) (bestState, bestStateScore) = (option, score);
        }
        return bestState;
    }

    private static string BuildCanonical(string text)
    {
        var s = " " + Normalize(text) + " ";
        if (SexualOrientation.IsMatch(s)) return "sexual orientation";
        s = HearAboutUs.Replace(s, " hear about this job ");
        foreach (var (phrase, replacement) in Synonyms) s = phrase.Replace(s, replacement);
        return Spaces.Replace(s, " ").Trim();
    }

    private static string Normalize(string text)
    {
        var s = text.Replace("İ", "i\u0307").ToLowerInvariant().Replace('‘', '\'').Replace('’', '\'').Replace('“', '"').Replace('”', '"');
        return Spaces.Replace(NotWording.Replace(s, " "), " ").Trim();
    }

    private static IEnumerable<string> Tokens(string text) =>
        Normalize(text).Split(' ').Select(t => t.Trim('.', '/', '-')).Where(t => t.Length > 1 && !TokenStop.Contains(t));

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var inter = a.Count(b.Contains);
        return (double)inter / (a.Count + b.Count - inter);
    }

    private static string LightStem(string w)
    {
        bool Ends(string suffix) => w.EndsWith(suffix, StringComparison.Ordinal);
        if (w.Contains('_') || w.Length <= 3) return w;
        if (Ends("ies") && w.Length > 5) return w[..^3] + "y";
        if (Ends("ing") && w.Length > 5) return w[..^3];
        if (Ends("ed") && w.Length > 4) return w[..^2];
        if (Ends("es") && w.Length > 4) return w[..^2];
        if (Ends("s") && w.Length > 4 && !Ends("ss")) return w[..^1];
        return w;
    }

    public static string QuestionTypeOf(string category, string control, string answer, IReadOnlyList<string> options, string question)
    {
        if (category == "salary") return "salary";
        if (category is "work_authorization" or "sponsorship") return "availability_authorization";
        if (category == "years_experience") return "experience";
        var trimmed = answer.Trim();
        if (AsksForText.IsMatch(question)) return trimmed.Length > 280 ? "long_form" : "technical";
        if (control == "textarea" || trimmed.Length > 280) return "long_form";
        if (control is "select" or "combobox") return "dropdown";
        var yesNoOptions = options.Count > 0 && options.All(o => YesNo.IsMatch(o.Trim()));
        if (control == "radio" && (yesNoOptions || (options.Count == 0 && YesNo.IsMatch(trimmed)))) return "yes_no";
        if (control is "radio" or "checkbox") return "multiple_choice";
        return Numeric.IsMatch(trimmed.Replace(",", "")) ? "numeric" : "short_text";
    }

    public static bool ContextsCompatible(string recordScope, string? recordPlatform, string? recordTitle, string? liveScope, string? livePlatform, string? liveTitle)
    {
        if (recordScope != "job") return true;
        if (string.IsNullOrEmpty(liveScope) || liveScope == "general") return false;
        if (!string.IsNullOrEmpty(recordPlatform) && !string.IsNullOrEmpty(livePlatform) && recordPlatform != livePlatform) return false;
        if (!string.IsNullOrEmpty(recordTitle) && !string.IsNullOrEmpty(liveTitle) && recordTitle != liveTitle) return false;
        return !string.IsNullOrEmpty(livePlatform) || !string.IsNullOrEmpty(liveTitle);
    }

    public static string? UnambiguousControlValue(string control, IReadOnlyList<string> options, string answer)
    {
        var value = answer.Trim();
        if (value.Length == 0 || IsPlaceholderOption(value)) return null;
        var choice = control is "radio" or "select" or "combobox" or "checkbox";
        if (!choice || options.Count == 0) return value;
        options = options.Where(o => !IsPlaceholderOption(o)).ToList();
        if (options.Count == 0) return value;
        var hits = options.Where(o => string.Equals(o.Trim(), value, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count == 1) return hits[0];
        if (hits.Count > 1) return null;
        var unitedStates = MatchUnitedStatesOption(options, value);
        if (unitedStates != null || IsUnitedStatesQuery(value)) return unitedStates;
        var state = MatchStateOption(options, value);
        if (state != null) return state;
        var eeo = MatchEeoOption(options, value);
        if (eeo != null) return eeo;
        if (NestedSourceFolders(options))
        {
            var family = OptionFamily(value);
            if (family is "job-board" or "company-site") return value;
            if (value.Contains("referral", StringComparison.OrdinalIgnoreCase)
                && options.Any(o => o.Contains("Referral", StringComparison.OrdinalIgnoreCase)))
                return value;
        }
        var wanted = OptionFamily(value);
        if (wanted is not null)
        {
            var familyHits = options.Where(o => OptionFamily(o) == wanted).ToList();
            if (familyHits.Count == 1) return familyHits[0];
        }
        var prefixHits = options.Where(o => OptionStartsWithAnswer(o, value)).ToList();
        if (prefixHits.Count == 1) return prefixHits[0];
        var dotted = prefixHits.FirstOrDefault(o => o.Trim().Equals(value + ".com", StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault(o => o.Trim().Equals(value + ".com", StringComparison.OrdinalIgnoreCase));
        if (dotted != null) return dotted;
        if (prefixHits.Count > 1) return null;
        return MatchOption(options, value);
    }

    public static bool IsPlaceholderOption(string? value)
    {
        var text = (value ?? "").Trim();
        return text.Length == 0
            || text.Equals("select", StringComparison.OrdinalIgnoreCase)
            || text.Equals("select one", StringComparison.OrdinalIgnoreCase)
            || text.Equals("select...", StringComparison.OrdinalIgnoreCase)
            || text.Equals("choose", StringComparison.OrdinalIgnoreCase)
            || text.Equals("choose one", StringComparison.OrdinalIgnoreCase)
            || text.Equals("please select", StringComparison.OrdinalIgnoreCase)
            || text.Equals("search", StringComparison.OrdinalIgnoreCase)
            || text.Equals("loading...", StringComparison.OrdinalIgnoreCase)
            || text.Equals("start typing...", StringComparison.OrdinalIgnoreCase)
            || text.Equals("pick date...", StringComparison.OrdinalIgnoreCase);
    }

    private static bool NestedSourceFolders(IReadOnlyList<string> options) =>
        options.Any(o => o.Trim().Equals("Job Board", StringComparison.OrdinalIgnoreCase))
        && options.Any(o => o.Contains("Career Websites", StringComparison.OrdinalIgnoreCase)
            || o.Contains("Employee Referral", StringComparison.OrdinalIgnoreCase)
            || o.Contains("Recruiting Events", StringComparison.OrdinalIgnoreCase));

    private static string? OptionFamily(string value)
    {
        var n = value.Trim().ToLowerInvariant();
        if (n.Length == 0) return null;
        if (n is "male" or "man" or "m") return "gender:male";
        if (n is "female" or "woman" or "f") return "gender:female";
        if (n is "prefer not to say" or "i don't wish to answer" or "i do not wish to answer" or "decline to self-identify" or "decline to self identify")
            return "prefer-not";
        if (n is "no" or "n" || n.StartsWith("no,") || n.StartsWith("no ")
            || n.Contains("do not have a disability") || n.Contains("don't have a disability"))
            return "no";
        if (n is "checked" or "check" or "i agree" or "agree" or "yes" or "y" || n.StartsWith("yes,") || n.StartsWith("yes ")
            || (n.Contains("have a disability") && !n.Contains("do not") && !n.Contains("don't")))
            return "yes";
        if (n is "indeed" or "dice" or "glassdoor" or "ziprecruiter" or "zip recruiter" or "monster"
            or "simplyhired" or "simply hired" or "job board" or "jobboard" || n.Contains("job board"))
            return "job-board";
        if (n is "company website" or "our web site" or "our website" or "company site"
            || n.Contains("company website") || n.Contains("our web site") || n.Contains("our website"))
            return "company-site";
        return null;
    }

    private static bool OptionStartsWithAnswer(string option, string answer)
    {
        var o = option.Trim().ToLowerInvariant();
        var v = answer.Trim().ToLowerInvariant();
        if (o.Length == 0 || v.Length == 0) return false;
        return o == v || o.StartsWith(v + " ") || o.StartsWith(v + ".") || o.StartsWith(v + "(") || o.StartsWith(v + " (") || o.StartsWith(v + ",") || o.StartsWith(v + "/") || o.StartsWith(v + "-");
    }

    private static readonly Regex UnitedStatesQuery = new(@"^(us|usa|u\.s\.a?\.?|united states(?: of america)?(?:\s*\(?\s*\+\s*1\s*\)?)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex UnitedStatesTerritory = new(@"\b(minor outlying islands|virgin islands)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex UnitedStatesOption = new(@"^(the\s+)?(united states(?: of america)?|usa|u\.s\.a?\.?|us)(?:\s*\(?\s*\+\s*1\s*\)?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool IsUnitedStatesCountry(string value) => IsUnitedStatesQuery(value) || IsUnitedStatesOption(value);

    public static bool IsUnitedStatesTerritory(string option) => UnitedStatesTerritory.IsMatch(option);

    public static bool LooksLikeUsState(string value) => ExpandUsState(value) != null;

    public static string? ExpandUsState(string value)
    {
        var text = value.Trim();
        if (text.Length == 0) return null;
        if (UsStates.TryGetValue(text, out var byAbbr)) return byAbbr;
        return UsStates.Values.FirstOrDefault(name => name.Equals(text, StringComparison.OrdinalIgnoreCase));
    }

    private static string? MatchStateOption(IReadOnlyList<string> options, string value)
    {
        var name = ExpandUsState(value);
        if (name is null) return null;
        var hits = options.Where(o =>
        {
            var text = o.Trim();
            return text.Equals(name, StringComparison.OrdinalIgnoreCase)
                || text.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase)
                || text.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith(name + "(", StringComparison.OrdinalIgnoreCase);
        }).ToList();
        return hits.Count == 1 ? hits[0] : hits.FirstOrDefault(o => o.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly Dictionary<string, string> UsStates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AL"] = "Alabama", ["AK"] = "Alaska", ["AZ"] = "Arizona", ["AR"] = "Arkansas", ["CA"] = "California",
        ["CO"] = "Colorado", ["CT"] = "Connecticut", ["DE"] = "Delaware", ["DC"] = "District of Columbia",
        ["FL"] = "Florida", ["GA"] = "Georgia", ["HI"] = "Hawaii", ["ID"] = "Idaho", ["IL"] = "Illinois",
        ["IN"] = "Indiana", ["IA"] = "Iowa", ["KS"] = "Kansas", ["KY"] = "Kentucky", ["LA"] = "Louisiana",
        ["ME"] = "Maine", ["MD"] = "Maryland", ["MA"] = "Massachusetts", ["MI"] = "Michigan", ["MN"] = "Minnesota",
        ["MS"] = "Mississippi", ["MO"] = "Missouri", ["MT"] = "Montana", ["NE"] = "Nebraska", ["NV"] = "Nevada",
        ["NH"] = "New Hampshire", ["NJ"] = "New Jersey", ["NM"] = "New Mexico", ["NY"] = "New York",
        ["NC"] = "North Carolina", ["ND"] = "North Dakota", ["OH"] = "Ohio", ["OK"] = "Oklahoma", ["OR"] = "Oregon",
        ["PA"] = "Pennsylvania", ["RI"] = "Rhode Island", ["SC"] = "South Carolina", ["SD"] = "South Dakota",
        ["TN"] = "Tennessee", ["TX"] = "Texas", ["UT"] = "Utah", ["VT"] = "Vermont", ["VA"] = "Virginia",
        ["WA"] = "Washington", ["WV"] = "West Virginia", ["WI"] = "Wisconsin", ["WY"] = "Wyoming",
    };

    private static bool IsUnitedStatesQuery(string value) => UnitedStatesQuery.IsMatch(value.Trim());

    private static bool IsUnitedStatesOption(string option)
    {
        var text = option.Trim();
        return text.Length > 0 && !IsUnitedStatesTerritory(text) && UnitedStatesOption.IsMatch(text);
    }

    private static string? MatchUnitedStatesOption(IReadOnlyList<string> options, string value)
    {
        if (!IsUnitedStatesQuery(value)) return null;
        var hits = options.Where(IsUnitedStatesOption).ToList();
        if (hits.Count == 0) return null;
        return hits.FirstOrDefault(o => o.Trim().Equals("United States", StringComparison.OrdinalIgnoreCase))
            ?? hits.FirstOrDefault(o => o.Trim().Contains("United States of America", StringComparison.OrdinalIgnoreCase))
            ?? hits.OrderBy(o => o.Trim().Length).First();
    }

    private static string? MatchEeoOption(IReadOnlyList<string> options, string value)
    {
        return MatchVeteranOption(options, value) ?? MatchRaceOption(options, value) ?? MatchGenderOption(options, value);
    }

    private static string? MatchVeteranOption(IReadOnlyList<string> options, string value)
    {
        var kind = VeteranKind(value);
        if (kind is null) return null;
        var hits = options.Where(o => VeteranKind(o) == kind).ToList();
        if (hits.Count == 1) return hits[0];
        if (kind is "not_protected" or "not_veteran")
        {
            var notVeteran = options.Where(o => VeteranKind(o) == "not_veteran").ToList();
            if (notVeteran.Count == 1) return notVeteran[0];
        }
        return hits.Count == 0 ? null : hits.OrderBy(o => o.Trim().Length).First();
    }

    private static string? VeteranKind(string value)
    {
        var n = value.Trim().ToLowerInvariant();
        if (n.Length == 0) return null;
        if (n.Contains("prefer not") || n.Contains("do not wish") || n.Contains("decline to")) return "decline";
        if (n.Contains("just not a protected") || n.Contains("but not a protected") || n.Contains("not a protected veteran") && n.Contains("veteran") && n.Contains("identify as a veteran"))
            return "veteran_not_protected";
        if (n.Contains("not a veteran") || n.Contains("i am not a veteran") || n is "no" or "n")
            return "not_veteran";
        if (n.Contains("not a protected veteran")) return "not_protected";
        if (n.Contains("one or more of the classifications") || n.Contains("identify as a protected veteran") || n.Contains("i am a protected veteran"))
            return "protected";
        return null;
    }

    private static string? MatchRaceOption(IReadOnlyList<string> options, string value)
    {
        var n = value.Trim().ToLowerInvariant();
        string? key = null;
        if (n.Contains("american indian") || n.Contains("alaska native")) key = "american indian";
        else if (n.Contains("pacific islander") || n.Contains("native hawaiian")) key = "pacific islander";
        else if (n.Contains("black") || n.Contains("african american")) key = "black";
        else if (n.Contains("hispanic") && !n.Contains("not hispanic")) key = "hispanic";
        else if (n.Contains("two or more")) key = "two or more";
        else if (n.Contains("asian")) key = "asian";
        else if (n.Contains("white")) key = "white";
        if (key is null) return null;
        var hits = options.Where(o =>
        {
            var text = o.Trim().ToLowerInvariant();
            if (key == "american indian") return text.Contains("american indian") || text.Contains("alaska native");
            if (key == "pacific islander") return text.Contains("pacific islander") || text.Contains("native hawaiian");
            if (key == "black") return text.Contains("black") || text.Contains("african american");
            if (key == "hispanic") return text.Contains("hispanic") && !text.Contains("not hispanic");
            return text.Contains(key);
        }).ToList();
        if (n.Contains("not hispanic"))
        {
            var notHispanic = hits.Where(o => o.Contains("Not Hispanic", StringComparison.OrdinalIgnoreCase)).ToList();
            if (notHispanic.Count == 1) return notHispanic[0];
        }
        return hits.Count == 1 ? hits[0] : null;
    }

    private static string? MatchGenderOption(IReadOnlyList<string> options, string value)
    {
        var family = OptionFamily(value);
        if (family is not ("gender:male" or "gender:female")) return null;
        var hits = options.Where(o => OptionFamily(o) == family).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }
}
