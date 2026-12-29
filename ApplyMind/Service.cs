using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.ApplyMind;

internal enum ProfileSync
{
    Correct,
    Preserve,
}

internal sealed partial class Service(Func<Store> store, string keyFile)
{
    private const string UserEntered = """{"kind":"user_entered","sourceAnswerId":null,"catalogId":null,"factId":null}""";
    private const string Autofill = """{"kind":"autofill","sourceAnswerId":null,"catalogId":null,"factId":null}""";
    private const string GeneralContext = """{"platform":null,"jobTitle":null,"skills":[],"location":null,"remote":null,"seniority":null,"employmentType":null,"scope":"general"}""";

    private static readonly HashSet<string> HeldQuestions =
    [
        "I am a Military or Veteran Spouse",
        "What is your minimum salary requirement?* What is your minimum salary requirement?",
        "Security Tool Experience:",
        "Desired salary",
    ];

    private readonly object _gate = new();
    private byte[]? _dek;

    private Store Db => store();
    private byte[] Dek() => _dek ??= Crypto.LoadOrCreateDek(keyFile);


    public object Status()
    {
        lock (_gate)
        {
            SeedCatalogWordings();
            SeedScrapedForms();
            SeedPrivacyConsentAnswers();
            CloseStaleReviews();
            CleanupUnfitFoundAnswers();
            var regrouped = RegroupPatterns();
            if (regrouped) TrainIfNeeded(true);
            var model = ActiveModel();
            var scraped = FormScrape.Load();
            return new
            {
                records = Count("SELECT COUNT(*) FROM applymind_records WHERE deleted_at IS NULL"),
                patterns = Count("SELECT COUNT(DISTINCT pattern_id) FROM applymind_records WHERE deleted_at IS NULL"),
                verified = Count("SELECT COUNT(*) FROM applymind_records WHERE deleted_at IS NULL AND status = 'verified'"),
                proposedFacts = Count("SELECT COUNT(*) FROM applymind_proposals WHERE status = 'proposed'"),
                confirmedFacts = Count("SELECT COUNT(*) FROM applymind_facts"),
                modelVersion = model?["version"].AsString(),
                tierAUnlocked = model?["tierAUnlocked"].AsBool() ?? false,
                trainedRecords = model?["records"].AsInt() ?? 0,
                trainTop1 = model?["reranker"]?["trainTop1"].AsNumber(),
                heldOutTop1 = model?["reranker"]?["heldOutTop1"].AsNumber(),
                heldOutAnswerable = model?["reranker"]?["heldOutAnswerable"].AsInt() ?? 0,
                lastTrainActivated = Db.MetaGet("applymind.lastTrainActivated") == "1",
                backupAt = Db.MetaGet("applymind.backupAt"),
                scrapedFields = scraped.Count,
                scrapedSources = scraped.Select(f => f.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                scrapedControls = scraped.GroupBy(f => f.Control).ToDictionary(g => g.Key, g => g.Count()),
            };
        }
    }

    private sealed record Proposal(string Id, string FactKey, string Kind, string Label, string? Country, string Question, string Value, int? FreshnessDays, string SourceAnswerId);

    public object Proposals()
    {
        lock (_gate) return ReadProposals();
    }

    private List<Proposal> ReadProposals()
    {
        var key = Dek();
        return Db.Query("SELECT * FROM applymind_proposals WHERE status = 'proposed' ORDER BY label").Select(r =>
        {
            var body = Crypto.OpenJson<JsonObject>(key, Text(r, "value_blob"));
            return new Proposal(Text(r, "id"), Text(r, "fact_key"), Text(r, "kind"), Text(r, "label"), r["country"]?.ToString(),
                body["question"].AsString() ?? "", body["value"].AsString() ?? "",
                r["freshness_days"] is null ? null : Convert.ToInt32(r["freshness_days"]), Text(r, "source_answer_id"));
        }).ToList();
    }

    public bool UsesKnownApplicationAnswer(JsonObject query) =>
        AsksForLanguageLevel(query) || AsksForRemoteWorkStates(query["question"].AsString() ?? "");

    public string? Exact(JsonObject query)
    {
        lock (_gate)
        {
            SeedCatalogWordings();
            SeedScrapedForms();
            SeedPrivacyConsentAnswers();
            RefreshNormalizedQuestions();
            CloseStaleReviews();
            query["context"] = ContextFromQuery(query);
            AttachScrapedOptions(query);
            RegroupPatterns();
            return AnswerUnlocked(query);
        }
    }

    private string? AnswerUnlocked(JsonObject query)
    {
        var question = query["question"].AsString() ?? "";
        if (SkipLearnLabel(question)) return null;
        if (IsProfileContactQuestion(question) || AsksForWorkAuthStatus(question) || AsksForWorkAuthYesNo(question) || AsksForSponsorship(question)
            || AsksForLanguageLevel(query) || AsksForRemoteWorkStates(question))
        {
            var identity = FitFoundAnswer(query, FindUnlocked(query));
            if (!string.IsNullOrWhiteSpace(identity)) return identity;
        }
        return FitFoundAnswer(query, MatchUnlocked(query)) ?? FitFoundAnswer(query, FindUnlocked(query));
    }

    public bool IsFitAnswer(JsonObject query, string? answer)
    {
        lock (_gate)
        {
            if (query["context"] is null) query["context"] = ContextFromQuery(query);
            AttachScrapedOptions(query);
            return !string.IsNullOrWhiteSpace(FitFoundAnswer(query, answer));
        }
    }

    public string? FitMappedAnswer(JsonObject query, string? answer)
    {
        lock (_gate)
        {
            if (query["context"] is null) query["context"] = ContextFromQuery(query);
            AttachScrapedOptions(query);
            var question = query["question"].AsString() ?? "";
            var control = query["control"].AsString() ?? "text";
            var options = Strings(query["options"]);
            var raw = (answer ?? "").Trim();
            if (question.Contains("non-compete", StringComparison.OrdinalIgnoreCase)
                && (raw.Equals("checked", StringComparison.OrdinalIgnoreCase) || raw.Equals("check", StringComparison.OrdinalIgnoreCase)))
            {
                var saved = FindSavedAnswer(question)
                    ?? FindFactOrSaved("employment.non_compete", Catalog.Find("non_compete")?.Prompt ?? "Are you subject to a non-compete or restrictive covenant?");
                if (!string.IsNullOrWhiteSpace(saved)) raw = saved;
            }
            if (KeepsNestedHearAbout(question, options, raw))
                return FitFoundAnswer(query, raw);
            var mapped = Questions.UnambiguousControlValue(control, options, raw) ?? raw;
            return FitFoundAnswer(query, mapped);
        }
    }

    public JsonArray ResumeRoles(string? jobKey)
    {
        var roles = new JsonArray();
        if (string.IsNullOrWhiteSpace(jobKey)) return roles;
        var resume = Db.GetSessionObject(jobKey)?["resume"] as JsonObject;
        if (resume?["experience"] is not JsonArray experience) return roles;
        foreach (var node in experience.OfType<JsonObject>())
        {
            roles.Add(new JsonObject
            {
                ["company"] = node["company_name"]?.DeepClone() ?? node["company"]?.DeepClone(),
                ["start"] = node["start"]?.DeepClone() ?? node["startDate"]?.DeepClone(),
                ["end"] = node["end"]?.DeepClone() ?? node["endDate"]?.DeepClone(),
            });
        }
        return roles;
    }

    public JsonObject GptContext(string? jobKey, JsonArray? filled = null)
    {
        lock (_gate)
        {
            var profile = Db.GetProfileObject() ?? new JsonObject();
            var candidate = new JsonObject();
            foreach (var key in new[]
                     {
                         "fullName", "email", "phone", "location", "city", "state", "country", "streetAddress",
                         "linkedinUrl", "githubUrl", "salaryPreference", "workAuthorizationNote",
                     })
            {
                if (profile[key].AsString() is { Length: > 0 } value) candidate[key] = value;
            }
            if (profile["approvedAnswers"] is JsonArray approved)
            {
                var saved = new JsonArray();
                foreach (var node in approved.OfType<JsonObject>().Take(40))
                {
                    var question = (node["questionPattern"].AsString() ?? node["question"].AsString() ?? "").Trim();
                    var answer = (node["answer"].AsString() ?? "").Trim();
                    if (question.Length == 0 || answer.Length == 0) continue;
                    saved.Add(new JsonObject { ["question"] = question, ["answer"] = answer });
                }
                candidate["approvedAnswers"] = saved;
            }

            var facts = new JsonArray();
            var keyBytes = Dek();
            foreach (var row in Db.Query("SELECT fact_key, value_blob FROM applymind_facts"))
            {
                var value = Crypto.OpenText(keyBytes, Text(row, "value_blob")).Trim();
                if (value.Length == 0) continue;
                facts.Add(new JsonObject { ["fact"] = Text(row, "fact_key"), ["answer"] = value });
            }

            JsonObject? session = null;
            if (!string.IsNullOrWhiteSpace(jobKey)) session = Db.GetSessionObject(jobKey);
            var resume = session?["resume"] as JsonObject;
            var resumeOut = new JsonObject();
            if (resume?["summary"].AsString() is { Length: > 0 } summary) resumeOut["summary"] = TrimText(summary, 800);
            if (resume?["headline"].AsString() is { Length: > 0 } headline) resumeOut["headline"] = headline;
            var skills = new JsonArray();
            foreach (var skill in ResumeSkills(resume).Take(40)) skills.Add(skill);
            if (skills.Count > 0) resumeOut["skills"] = skills;
            if (resume?["experience"] is JsonArray experience)
            {
                var roles = new JsonArray();
                foreach (var node in experience.OfType<JsonObject>().Take(8))
                {
                    roles.Add(new JsonObject
                    {
                        ["company"] = node["company_name"]?.DeepClone() ?? node["company"]?.DeepClone(),
                        ["title"] = node["role_title"]?.DeepClone() ?? node["title"]?.DeepClone(),
                        ["location"] = node["location"]?.DeepClone(),
                        ["dates"] = string.Join(" – ", new[] { node["start"].AsString() ?? node["startDate"].AsString(), node["end"].AsString() ?? node["endDate"].AsString() }.Where(x => !string.IsNullOrWhiteSpace(x))),
                        ["description"] = TrimText(RoleText(node), 900),
                    });
                }
                resumeOut["experience"] = roles;
            }

            var job = session?["job"] as JsonObject ?? new JsonObject();
            var jobOut = new JsonObject
            {
                ["title"] = job["title"]?.DeepClone(),
                ["company"] = job["company"]?.DeepClone(),
                ["location"] = job["location"]?.DeepClone(),
                ["description"] = TrimText(job["description"].AsString() ?? "", 2200),
            };

            return new JsonObject
            {
                ["candidate"] = candidate,
                ["savedAnswers"] = facts,
                ["resume"] = resumeOut,
                ["job"] = jobOut,
                ["filled"] = filled?.DeepClone() ?? new JsonArray(),
            };
        }
    }

    private static string RoleText(JsonObject role)
    {
        var text = role["role_description"].AsString()?.Trim() ?? "";
        if (text.Length > 0) return text;
        if (role["bullets"] is not JsonArray bullets) return "";
        return string.Join(" ", bullets.Select(b => b.AsString()?.Trim()).Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    private static string TrimText(string text, int max)
    {
        var value = text.Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }

    public object TrainNow()
    {
        lock (_gate)
        {
            RegroupPatterns();
            var trained = TrainIfNeeded(true);
            return new
            {
                trained = trained.Ran,
                activated = trained.Activated,
                version = trained.Model?["version"].AsString(),
                records = trained.Model?["records"].AsInt() ?? 0,
                patterns = trained.Model?["patterns"].AsInt() ?? 0,
                heldOutTop1 = trained.Model?["reranker"]?["heldOutTop1"].AsNumber(),
            };
        }
    }

    public object LearnSuccessfulApplication(JsonArray fields)
    {
        lock (_gate)
        {
            SeedCatalogWordings();
            SeedScrapedForms();
            SeedPrivacyConsentAnswers();
            var settings = Db.KvGetNode(Paths.SettingsKey) as JsonObject;
            var learnDemographics = settings?["learnDemographics"].AsBool() != false;
            var items = new JsonArray();
            foreach (var node in fields)
            {
                if (node is not JsonObject field) continue;
                var question = (field["label"].AsString() ?? field["question"].AsString() ?? "").Trim();
                var answer = (field["currentValue"].AsString() ?? field["answer"].AsString() ?? "").Trim();
                var control = ControlOf(field["control"].AsString());
                var sensitive = field["sensitive"].AsString() ?? "";
                if (question.Length == 0 || answer.Length == 0 || IsBlankValue(answer)) continue;
                if (control == "file" || ((sensitive == "legal_consent" || FormScrape.IsLegal(question, Strings(field["options"]), field["context"].AsString())) && !FormScrape.IsPrivacyConsent(question, field["context"].AsString()))) continue;
                if (SkipLearnLabel(question)) continue;
                var catalog = Catalog.Match(question) ?? Catalog.MatchLoose(question);
                var factKey = field["factKey"].AsString() ?? (catalog is null ? null : Plan.FactKeyForCatalog(catalog.Id));
                var demographic = sensitive is "demographic" or "gender" or "race" or "sexual_orientation"
                    || factKey is "eeo.gender" or "eeo.race_ethnicity" or "eeo.pronouns" or "eeo.sexual_orientation";
                if (demographic && !learnDemographics) continue;
                var item = new JsonObject
                {
                    ["kind"] = "verified",
                    ["question"] = question,
                    ["answer"] = answer,
                    ["control"] = control,
                    ["category"] = catalog?.Id ?? (FormScrape.IsPrivacyConsent(question, field["context"].AsString()) ? "privacy_consent" : sensitive.Length > 0 ? sensitive : "general"),
                    ["options"] = field["options"]?.DeepClone() ?? new JsonArray(),
                    ["longForm"] = control == "textarea" || answer.Length > 280,
                    ["factKey"] = factKey,
                };
                items.Add(item);
            }
            if (items.Count == 0) return new { learned = 0, trained = false };
            var learned = LearnSuccessfulUnlocked(items);
            RegroupPatterns();
            var trained = TrainIfNeeded(true);
            return new
            {
                learned,
                trained = trained.Ran,
                activated = trained.Activated,
                version = trained.Model?["version"].AsString(),
                patterns = trained.Model?["patterns"].AsInt() ?? 0,
                heldOutTop1 = trained.Model?["reranker"]?["heldOutTop1"].AsNumber(),
            };
        }
    }

    public object LearnFromResumeReadyApplications()
    {
        lock (_gate)
        {
            SeedCatalogWordings();
            SeedScrapedForms();
            var items = CollectResumeReadyAnswers(null);
            return TrainResumeReadyAnswers(items.Items, items.Applications);
        }
    }

    public object LearnFromResumeReadyJob(string jobKey)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(jobKey)) return new { learned = 0, trained = false, applications = 0 };
            SeedCatalogWordings();
            SeedScrapedForms();
            var items = CollectResumeReadyAnswers(jobKey);
            return TrainResumeReadyAnswers(items.Items, items.Applications);
        }
    }

    public List<object> Reviews()
    {
        lock (_gate)
        {
            var key = Dek();
            var items = Db.Query("SELECT * FROM applymind_reviews WHERE status = 'open' ORDER BY created_at").Select(r => (object)new
            {
                id = Text(r, "id"),
                kind = Text(r, "kind") == "conflict" ? "conflict" : "review",
                question = Text(r, "question"),
                answer = Crypto.OpenText(key, Text(r, "answer_blob")),
                otherAnswer = r["other_answer_blob"] is null ? null : Crypto.OpenText(key, Text(r, "other_answer_blob")),
                origin = Text(r, "origin"),
                otherOrigin = r["other_origin"]?.ToString(),
                normalizedQuestion = Text(r, "normalized_question"),
            }).ToList();
            items.AddRange(ReadProposals().Select(p => (object)new
            {
                id = p.Id,
                kind = "fact",
                question = p.Label,
                answer = p.Value,
                otherAnswer = (string?)null,
                origin = p.Country is { Length: > 0 } ? $"Proposed fact · {p.Country}" : "Proposed fact",
                otherOrigin = p.Question,
                normalizedQuestion = p.FactKey,
            }));
            return items;
        }
    }

    public List<string> Blocked()
    {
        lock (_gate)
        {
            CloseStaleReviews();
            return BlockedQuestions().ToList();
        }
    }

    private HashSet<string> BlockedQuestions()
    {
        var found = Db.Query("SELECT normalized_question FROM applymind_reviews WHERE status = 'open'").Select(r => Text(r, "normalized_question").Trim()).ToHashSet();
        foreach (var r in Db.Query("SELECT normalized_question, provenance_json FROM applymind_records WHERE deleted_at IS NULL"))
            if (IsHeld(r["provenance_json"])) found.Add(Text(r, "normalized_question").Trim());
        found.RemoveWhere(question => IsProfileContactQuestion(question));
        return found;
    }

    public object FillContext()
    {
        lock (_gate)
        {
            SeedCatalogWordings();
            SeedScrapedForms();
            var key = Dek();
            var wordings = Db.Query("SELECT fact_key, normalized_question FROM applymind_fact_wordings").ToLookup(r => Text(r, "fact_key"), r => Text(r, "normalized_question"));
            var choices = Db.Query("SELECT fact_key, options_key, choice FROM applymind_fact_choices").ToLookup(r => Text(r, "fact_key"));
            var facts = Db.Query("SELECT fact_key, kind, country, value_blob FROM applymind_facts").Select(r =>
            {
                var factKey = Text(r, "fact_key");
                return new
                {
                    factKey,
                    family = Text(r, "kind"),
                    country = r["country"]?.ToString(),
                    value = Crypto.OpenText(key, Text(r, "value_blob")),
                    wordings = wordings[factKey].ToList(),
                    choices = choices[factKey].Select(c => new { optionsKey = Text(c, "options_key"), choice = Text(c, "choice") }).ToList(),
                };
            }).ToList();
            var drafts = new Dictionary<string, string>();
            foreach (var status in new[] { "accepted", "verified" })
                foreach (var r in Db.Query("SELECT normalized_question, answer_blob FROM applymind_records WHERE deleted_at IS NULL AND status = $s AND question_type = 'long_form'", ("$s", status)))
                    drafts[Text(r, "normalized_question")] = Crypto.OpenJson<string>(key, Text(r, "answer_blob"));
            return new { facts, drafts };
        }
    }


    public int AcceptFills(JsonArray items)
    {
        lock (_gate) return AcceptFills(items.OfType<JsonObject>(), JsonUtil.Now());
    }

    private int AcceptFills(IEnumerable<JsonObject> items, string now)
    {
        var key = Dek();
        return Db.InTransaction(() =>
        {
            var n = 0;
            foreach (var item in items)
            {
                var question = (item["question"].AsString() ?? "").Trim();
                var answer = (item["answer"].AsString() ?? "").Trim();
                var normalized = Questions.Canonicalize(question);
                if (question.Length == 0 || answer.Length == 0 || normalized.Trim().Length == 0) continue;
                var fitQuery = new JsonObject
                {
                    ["question"] = question,
                    ["control"] = item["control"]?.DeepClone(),
                    ["options"] = item["options"]?.DeepClone() ?? new JsonArray(),
                    ["jobKey"] = item["jobKey"]?.DeepClone(),
                };
                fitQuery["context"] = ContextFromQuery(fitQuery);
                if (FitFoundAnswer(fitQuery, answer) is null) continue;
                if (Db.Scalar("SELECT id FROM applymind_records WHERE deleted_at IS NULL AND status = 'verified' AND normalized_question = $n", ("$n", normalized)) != null) continue;
                var id = "ac_" + Sha(normalized)[..24];
                var blob = Crypto.SealJson(key, answer);
                var category = CategoryOf(item);
                var options = Strings(item["options"]);
                var control = ControlOf(item["control"].AsString());
                var type = Questions.QuestionTypeOf(category, control, answer, options, question);
                if (control == "text")
                {
                    if (type is "availability_authorization" or "yes_no" or "multiple_choice") control = "radio";
                    else if (type == "dropdown" || options.Length > 0) control = "combobox";
                    else if (type == "long_form") control = "textarea";
                }
                var existing = Db.Query("SELECT answer_blob, deleted_at FROM applymind_records WHERE id = $id", ("$id", id)).FirstOrDefault();
                var patternId = PatternIdFor(question, category, type);
                UpsertPattern(patternId, category, normalized, now);
                if (existing is null)
                {
                    InsertRecord(new RecordRow(id, null, patternId, question, normalized, category, type, JsonUtil.Stringify(options), "accepted", Autofill, GeneralContext, null, now, null, blob, control), now);
                }
                else
                {
                    if (existing["deleted_at"] is null && Crypto.OpenJson<string>(key, Text(existing, "answer_blob")).Trim() == answer) continue;
                    Db.Exec(@"UPDATE applymind_records SET pattern_id = $pat, original_question = $q, normalized_question = $n, category = $c, question_type = $qt, control = $ctl,
                        options_json = $o, status = 'accepted', provenance_json = $p, answer_blob = $b, deleted_at = NULL, updated_at = $t WHERE id = $id",
                        ("$pat", patternId), ("$q", question), ("$n", normalized), ("$c", category), ("$qt", type), ("$ctl", control), ("$o", JsonUtil.Stringify(options)), ("$p", Autofill), ("$b", blob), ("$t", now), ("$id", id));
                }
                AddHistory(id, now, "accepted", "accepted", blob);
                n++;
            }
            return n;
        });
    }

    public object LearnPage(JsonArray items, bool learnDemographics)
    {
        lock (_gate)
        {
            SeedCatalogWordings();
            SeedScrapedForms();
            var now = JsonUtil.Now();
            var all = items.OfType<JsonObject>().ToList();
            bool IsAccepted(JsonObject i) => i["kind"].AsString() == "accepted";
            bool IsLong(JsonObject i) => i["longForm"].AsBool() == true;
            var accepted = AcceptFills(all.Where(i => IsAccepted(i) && !IsLong(i)), now);

            var profileAnswers = new List<object>();
            var longFormIds = new List<string>();
            var prompts = new List<object>();
            var changed = accepted > 0;
            foreach (var item in all)
            {
                var question = item["question"].AsString() ?? "";
                var answer = item["answer"].AsString() ?? "";
                var factKey = item["factKey"].AsString();
                var demographic = factKey != null && new[] { "eeo.gender", "eeo.race", "eeo.pronouns", "eeo.sexual_orientation" }.Any(p => factKey.StartsWith(p, StringComparison.Ordinal));
                if (demographic && !learnDemographics) continue;
                if (IsLong(item))
                {
                    LearnLongForm(item, question, answer, now, IsAccepted(item) ? "accepted" : "verified");
                    longFormIds.Add("kr_long_" + Sha($"{Questions.Canonicalize(question).Trim()}|{item["company"].AsString()}|{item["jobTitle"].AsString()}")[..24]);
                    changed |= !IsAccepted(item);
                    continue;
                }
                RememberFactFill(item, question, answer);
                if (IsAccepted(item)) continue;
                changed |= ReleaseQuestion(question, answer, now);
                if (!string.IsNullOrEmpty(factKey) && item["optionsKey"].AsString() is { Length: > 0 } optionsKey && answer.Length > 0)
                    Db.Exec("INSERT INTO applymind_fact_choices(fact_key, options_key, choice) VALUES ($f, $o, $c) ON CONFLICT(fact_key, options_key) DO UPDATE SET choice = excluded.choice",
                        ("$f", factKey), ("$o", optionsKey), ("$c", answer));
                profileAnswers.Add(new
                {
                    category = CategoryOf(item),
                    questionPattern = question,
                    answer,
                    control = item["control"].AsString() ?? "text",
                    options = Strings(item["options"]),
                });
                if (!string.IsNullOrEmpty(factKey) && item["factLabel"].AsString() is { Length: > 0 } label && ShouldAskAboutFact(factKey))
                    prompts.Add(new { factKey, label, value = answer, question, country = item["country"].AsString() });
            }
            return new { profileAnswers, longFormIds, prompts, trained = TrainIfNeeded(changed).Ran };
        }
    }

    private string? MatchUnlocked(JsonObject query)
    {
        var question = query["question"].AsString() ?? "";
        if (SkipLearnLabel(question)) return null;
        var normalized = Questions.Canonicalize(question).Trim();
        if (normalized.Length == 0 || BlockedQuestions().Contains(normalized)) return null;
        if (FormScrape.IsLegal(question, Strings(query["options"]), query["fieldContext"].AsString()) && !FormScrape.IsPrivacyConsent(question, query["fieldContext"].AsString())) return null;
        var key = Dek();
        var live = query["context"] as JsonObject;
        var control = query["control"].AsString() ?? "text";
        var options = Strings(query["options"]);
        var answers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var status in new[] { "verified", "accepted" })
        {
            answers.Clear();
            foreach (var r in Db.Query("SELECT normalized_question, original_question, answer_blob, context_json FROM applymind_records WHERE deleted_at IS NULL AND status = $s AND question_type != 'long_form'", ("$s", status)))
            {
                var stored = Text(r, "normalized_question").Trim();
                var fromOriginal = Questions.Canonicalize(Text(r, "original_question")).Trim();
                if (stored != normalized && fromOriginal != normalized) continue;
                var context = ContextOf(r["context_json"]);
                if (!Questions.ContextsCompatible(context["scope"].AsString() ?? "general", context["platform"].AsString(), context["jobTitle"].AsString(),
                        live?["scope"].AsString(), live?["platform"].AsString(), live?["jobTitle"].AsString())) continue;
                var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
                if (AsksForWorkAuthStatus(question) && IsYesNo(answer)) continue;
                if (answer.Length > 0) answers.Add(answer);
            }
            if (answers.Count == 1)
            {
                var raw = answers.First();
                var mapped = Questions.UnambiguousControlValue(control, options, raw);
                if (!string.IsNullOrEmpty(mapped)) return mapped;
                return raw;
            }
            if (answers.Count > 1) return null;
        }

        var catalog = Catalog.Match(question) ?? Catalog.MatchLoose(question);
        if (catalog != null && !(AsksForWorkAuthStatus(question) && catalog.Id is "work_auth_us" or "sponsorship"))
        {
            var saved = FindSavedAnswer(catalog.Prompt) ?? FindSavedAnswerExact(catalog.Prompt, key);
            if (string.IsNullOrWhiteSpace(saved))
            {
                var factKey = Plan.FactKeyForCatalog(catalog.Id);
                if (factKey is { Length: > 0 })
                {
                    var blob = Db.Scalar("SELECT value_blob FROM applymind_facts WHERE fact_key = $k", ("$k", factKey))?.ToString();
                    if (!string.IsNullOrEmpty(blob)) saved = Crypto.OpenText(key, blob).Trim();
                }
            }
            var mappedCatalog = string.IsNullOrWhiteSpace(saved) ? null : Questions.UnambiguousControlValue(control, options, saved);
            if (!string.IsNullOrEmpty(mappedCatalog)) return mappedCatalog;
        }

        var patterned = PatternAnswer(question, control, options, live, key);
        if (!string.IsNullOrWhiteSpace(patterned)) return patterned;

        var longForm = LongFormAnswer(question, live, key);
        if (!string.IsNullOrWhiteSpace(longForm)) return longForm;
        if (AsksForWorkAuthStatus(question)) return null;
        return SimilarAnswer(question, control, options, live, key);
    }

    private string? PatternAnswer(string question, string control, string[] options, JsonObject? live, byte[] key)
    {
        var type = Questions.QuestionTypeOf(Catalog.MatchPattern(question)?.Id ?? "general", control, "", options, question);
        var patternId = PatternIdFor(question, Catalog.MatchPattern(question)?.Id ?? "general", type);
        var answers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var status in new[] { "verified", "accepted" })
        {
            answers.Clear();
            foreach (var r in Db.Query("SELECT answer_blob, context_json FROM applymind_records WHERE deleted_at IS NULL AND status = $s AND pattern_id = $p AND question_type != 'long_form'", ("$s", status), ("$p", patternId)))
            {
                var context = ContextOf(r["context_json"]);
                if (!Questions.ContextsCompatible(context["scope"].AsString() ?? "general", context["platform"].AsString(), context["jobTitle"].AsString(),
                        live?["scope"].AsString(), live?["platform"].AsString(), live?["jobTitle"].AsString())) continue;
                var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
                if (AsksForWorkAuthStatus(question) && IsYesNo(answer)) continue;
                if (answer.Length > 0) answers.Add(answer);
            }
            if (answers.Count == 1)
            {
                var raw = answers.First();
                var mapped = Questions.UnambiguousControlValue(control, options, raw);
                if (!string.IsNullOrEmpty(mapped)) return mapped;
                return raw;
            }
            if (answers.Count > 1) return null;
        }
        return null;
    }

    private string? LongFormAnswer(string question, JsonObject? live, byte[] key)
    {
        string? best = null;
        var bestScore = 0d;
        foreach (var status in new[] { "verified", "accepted" })
        {
            foreach (var r in Db.Query("SELECT original_question, answer_blob, context_json FROM applymind_records WHERE deleted_at IS NULL AND status = $s AND question_type = 'long_form'", ("$s", status)))
            {
                var original = Text(r, "original_question");
                var similarity = Questions.QuestionSimilarity(question, original);
                if (similarity < 0.78 && Questions.Canonicalize(question).Trim() != Questions.Canonicalize(original).Trim()) continue;
                var context = ContextOf(r["context_json"]);
                if (!Questions.ContextsCompatible(context["scope"].AsString() ?? "general", context["platform"].AsString(), context["jobTitle"].AsString(),
                        live?["scope"].AsString(), live?["platform"].AsString(), live?["jobTitle"].AsString())) continue;
                var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
                if (answer.Length == 0) continue;
                if (best is null || similarity > bestScore)
                {
                    best = answer;
                    bestScore = similarity;
                }
            }
            if (best != null) break;
        }
        return best;
    }

    internal static bool AsksForWorkAuthStatus(string question)
    {
        var text = question.ToLowerInvariant();
        if (text.Contains("authorization status") || text.Contains("work authorization status")) return true;
        return text.Contains("citizen") && (text.Contains("permanent resident") || text.Contains("h1b") || text.Contains("h-1b") || text.Contains("opt"));
    }

    private string? SimilarAnswer(string question, string control, string[] options, JsonObject? live, byte[] key)
    {
        var model = ActiveModel();
        var category = Catalog.MatchLoose(question)?.Id ?? "general";
        var type = Questions.QuestionTypeOf(category, control, "", options, question);
        var query = new TrainingRecord("query", PatternIdFor(question, category, type), category, type, Questions.Canonicalize(question), question);
        string? bestAnswer = null;
        var bestScore = 0d;
        string? secondAnswer = null;
        var secondScore = 0d;
        foreach (var status in new[] { "verified", "accepted" })
        {
            foreach (var r in Db.Query("SELECT id, pattern_id, category, question_type, normalized_question, original_question, answer_blob, context_json FROM applymind_records WHERE deleted_at IS NULL AND status = $s AND question_type != 'long_form'", ("$s", status)))
            {
                var original = Text(r, "original_question");
                var candidate = new TrainingRecord(Text(r, "id"), Text(r, "pattern_id"), Text(r, "category"), Text(r, "question_type"), Text(r, "normalized_question"), original);
                var similarity = Questions.QuestionSimilarity(question, original);
                var samePattern = candidate.PatternId == query.PatternId;
                var rank = Train.ScorePair(model, query, candidate);
                if (!samePattern && rank < 0.62 && !CompatibleQuestions(question, original)) continue;
                var context = ContextOf(r["context_json"]);
                if (!Questions.ContextsCompatible(context["scope"].AsString() ?? "general", context["platform"].AsString(), context["jobTitle"].AsString(),
                        live?["scope"].AsString(), live?["platform"].AsString(), live?["jobTitle"].AsString())) continue;
                if (!samePattern && rank < 0.55 && similarity < 0.62) continue;
                var score = samePattern ? Math.Max(rank, 0.92) : rank;
                var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
                if (answer.Length == 0) continue;
                if (bestAnswer is null || score > bestScore)
                {
                    if (bestAnswer != null && !string.Equals(bestAnswer, answer, StringComparison.OrdinalIgnoreCase))
                    {
                        secondAnswer = bestAnswer;
                        secondScore = bestScore;
                    }
                    bestAnswer = answer;
                    bestScore = score;
                }
                else if (!string.Equals(bestAnswer, answer, StringComparison.OrdinalIgnoreCase) && score > secondScore)
                {
                    secondAnswer = answer;
                    secondScore = score;
                }
            }
            if (bestAnswer != null) break;
        }
        if (bestAnswer is null) return null;
        if (secondAnswer != null && bestScore - secondScore < 0.06) return null;
        return Questions.UnambiguousControlValue(control, options, bestAnswer);
    }

    private static bool CompatibleQuestions(string query, string candidate)
    {
        var queryWords = Questions.QuestionWords(query).ToHashSet(StringComparer.Ordinal);
        var candidateWords = Questions.QuestionWords(candidate).ToHashSet(StringComparer.Ordinal);
        if (queryWords.Count == 0 || candidateWords.Count == 0) return false;
        var extra = queryWords.Count(w => !candidateWords.Contains(w));
        var similarity = Questions.QuestionSimilarity(query, candidate);
        if (extra >= 3 && similarity < 0.7) return false;
        return similarity >= 0.45 || extra == 0;
    }

    private (JsonArray Items, int Applications) CollectResumeReadyAnswers(string? jobKey)
    {
        var settings = Db.KvGetNode(Paths.SettingsKey) as JsonObject;
        var learnDemographics = settings?["learnDemographics"].AsBool() != false;
        var items = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var applications = 0;
        var sql = string.IsNullOrWhiteSpace(jobKey)
            ? "SELECT job_key, stage FROM applications WHERE stage IN ('Resume Ready', 'Ready to Apply')"
            : "SELECT job_key, stage FROM applications WHERE job_key = $k AND stage IN ('Resume Ready', 'Ready to Apply')";
        var rows = string.IsNullOrWhiteSpace(jobKey)
            ? Db.Query(sql)
            : Db.Query(sql, ("$k", jobKey));
        foreach (var row in rows)
        {
            var key = Text(row, "job_key");
            var session = Db.GetSessionObject(key);
            if (session?["fieldProposals"] is not JsonArray proposals || proposals.Count == 0) continue;
            var added = 0;
            foreach (var node in proposals)
            {
                if (node is not JsonObject field) continue;
                var status = field["status"].AsString() ?? "";
                var answer = (field["proposedValue"].AsString() ?? field["currentValue"].AsString() ?? "").Trim();
                if (status is not ("filled" or "user-completed" or "skipped")) continue;
                var question = (field["label"].AsString() ?? "").Trim();
                var control = ControlOf(field["control"].AsString());
                var sensitive = field["sensitive"].AsString() ?? "";
                if (question.Length == 0 || answer.Length == 0 || IsBlankValue(answer)) continue;
                if (control == "file" || ((sensitive == "legal_consent" || FormScrape.IsLegal(question, Strings(field["options"]), field["context"].AsString())) && !FormScrape.IsPrivacyConsent(question, field["context"].AsString()))) continue;
                if (SkipLearnLabel(question)) continue;
                if (AsksForWorkAuthStatus(question) && IsYesNo(answer)) continue;
                var fitQuery = new JsonObject
                {
                    ["question"] = question,
                    ["control"] = control,
                    ["options"] = field["options"]?.DeepClone() ?? new JsonArray(),
                    ["sensitive"] = sensitive,
                    ["jobKey"] = key,
                };
                fitQuery["context"] = ContextFromQuery(fitQuery);
                if (FitFoundAnswer(fitQuery, answer) is null) continue;
                var catalog = Catalog.Match(question) ?? Catalog.MatchLoose(question);
                var factKey = catalog is null ? null : Plan.FactKeyForCatalog(catalog.Id);
                var demographic = sensitive is "demographic" or "gender" or "race" or "sexual_orientation"
                    || factKey is "eeo.gender" or "eeo.race_ethnicity" or "eeo.pronouns" or "eeo.sexual_orientation";
                if (demographic && !learnDemographics) continue;
                var stamp = Questions.Canonicalize(question).Trim() + "\n" + answer;
                if (!seen.Add(stamp)) continue;
                items.Add(new JsonObject
                {
                    ["question"] = question,
                    ["answer"] = answer,
                    ["control"] = control,
                    ["category"] = catalog?.Id ?? (sensitive.Length > 0 ? sensitive : "general"),
                    ["options"] = field["options"]?.DeepClone() ?? new JsonArray(),
                });
                added++;
            }
            if (added > 0) applications++;
        }
        return (items, applications);
    }

    private object TrainResumeReadyAnswers(JsonArray items, int applications)
    {
        if (items.Count == 0) return new { applications, learned = 0, trained = false };
        var learned = AcceptFills(items.OfType<JsonObject>(), JsonUtil.Now());
        var trained = TrainIfNeeded(true);
        return new
        {
            applications,
            learned,
            trained = trained.Ran,
            version = trained.Model?["version"].AsString(),
            records = trained.Model?["records"].AsInt() ?? 0,
        };
    }

    private int LearnSuccessfulUnlocked(JsonArray items)
    {
        var now = JsonUtil.Now();
        var key = Dek();
        var n = 0;
        foreach (var item in items.OfType<JsonObject>())
        {
            var question = (item["question"].AsString() ?? "").Trim();
            var answer = (item["answer"].AsString() ?? "").Trim();
            var normalized = Questions.Canonicalize(question).Trim();
            if (question.Length == 0 || answer.Length == 0 || normalized.Length == 0) continue;
            if (normalized is "role description" or "job title" or "company" or "company name") continue;
            if (AsksForWorkAuthStatus(question) && IsYesNo(answer)) continue;
            var fitQuery = new JsonObject
            {
                ["question"] = question,
                ["control"] = item["control"]?.DeepClone(),
                ["options"] = item["options"]?.DeepClone() ?? new JsonArray(),
                ["jobKey"] = item["jobKey"]?.DeepClone(),
            };
            fitQuery["context"] = ContextFromQuery(fitQuery);
            if (FitFoundAnswer(fitQuery, answer) is null) continue;
            if (item["longForm"].AsBool() == true)
            {
                if (LearnLongForm(item, question, answer, now, "verified")) n++;
                continue;
            }
            RememberFactFill(item, question, answer);
            ReleaseQuestion(question, answer, now);
            var idHint = "ok_" + Sha(normalized)[..24];
            var existing = Db.Query("SELECT id, answer_blob, status, deleted_at FROM applymind_records WHERE id = $id OR (deleted_at IS NULL AND normalized_question = $n) ORDER BY CASE WHEN deleted_at IS NULL THEN 0 ELSE 1 END, CASE status WHEN 'verified' THEN 0 ELSE 1 END", ("$id", idHint), ("$n", normalized)).FirstOrDefault();
            var blob = Crypto.SealJson(key, answer);
            var category = CategoryOf(item);
            var options = Strings(item["options"]);
            var control = ControlOf(item["control"].AsString());
            var type = Questions.QuestionTypeOf(category, control, answer, options, question);
            var patternId = PatternIdFor(question, category, type);
            if (existing is null)
            {
                var id = idHint;
                UpsertPattern(patternId, category, normalized, now);
                InsertRecord(new RecordRow(id, null, patternId, question, normalized, category, type, JsonUtil.Stringify(options), "verified", UserEntered, GeneralContext, null, now, null, blob, control), now);
                AddHistory(id, now, "verified", "verified", blob);
                n++;
            }
            else
            {
                var id = Text(existing, "id");
                var previous = Crypto.OpenJson<string>(key, Text(existing, "answer_blob")).Trim();
                var same = existing["deleted_at"] is null
                    && Text(existing, "status") == "verified"
                    && string.Equals(previous, answer, StringComparison.Ordinal);
                if (same) continue;
                Db.Exec(@"UPDATE applymind_records SET pattern_id = $pat, original_question = $q, category = $c, question_type = $qt, control = $ctl, options_json = $o,
                    status = 'verified', provenance_json = $p, answer_blob = $b, confirmed_at = $t, updated_at = $t, deleted_at = NULL WHERE id = $id",
                    ("$pat", patternId), ("$q", question), ("$c", category), ("$qt", type), ("$ctl", control), ("$o", JsonUtil.Stringify(options)), ("$p", UserEntered), ("$b", blob), ("$t", now), ("$id", id));
                if (!string.Equals(previous, answer, StringComparison.Ordinal) || Text(existing, "status") != "verified")
                    AddHistory(id, now, "verified", "verified", blob);
                n++;
            }
        }
        return n;
    }

    private static bool SkipLearnLabel(string question)
    {
        var text = question.Trim();
        return text.Equals("Resume/CV", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Cover Letter", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Pick date...", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Start typing...", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Phone Extension", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Extension", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(text, @"\b(phone\s*)?extension\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    private static bool IsBlankValue(string value)
    {
        var text = value.Trim();
        return text.Length == 0
            || text.Equals("select", StringComparison.OrdinalIgnoreCase)
            || text.Equals("select one", StringComparison.OrdinalIgnoreCase)
            || text.Equals("choose one", StringComparison.OrdinalIgnoreCase)
            || text.Equals("start typing...", StringComparison.OrdinalIgnoreCase)
            || text.Equals("pick date...", StringComparison.OrdinalIgnoreCase)
            || text.Equals("please select", StringComparison.OrdinalIgnoreCase)
            || text.Equals("search", StringComparison.OrdinalIgnoreCase)
            || text.Equals("loading...", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPlaceholderChoice(string value) => IsBlankValue(value);

    private static bool AsksForSpokenLanguage(string question)
    {
        var text = question.Trim().TrimEnd('*', '✱', ' ');
        return text.Equals("Language", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Languages", StringComparison.OrdinalIgnoreCase);
    }

    private bool ReleaseQuestion(string question, string answer, string now)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        var review = Db.Query("SELECT id, record_id FROM applymind_reviews WHERE status = 'open' AND normalized_question = $n", ("$n", normalized)).FirstOrDefault();
        var recordId = review?["record_id"]?.ToString();
        var row = LiveRecord(recordId, normalized);
        if (row is null)
        {
            if (review is null) return false;
            CloseReview(Text(review, "id"), now);
            return true;
        }
        if (review is null && !IsHeld(row["provenance_json"])) return false;
        SetVerified(Text(row, "id"), UserEntered, answer, "corrected", now);
        if (review != null) CloseReview(Text(review, "id"), now);
        CloseReviewsForQuestion(normalized, now);
        return true;
    }

    private Dictionary<string, object?>? LiveRecord(string? recordId, string normalized)
    {
        if (!string.IsNullOrEmpty(recordId))
        {
            var byId = Db.Query("SELECT id, provenance_json, deleted_at FROM applymind_records WHERE id = $id", ("$id", recordId)).FirstOrDefault();
            if (byId != null && byId["deleted_at"] is null) return byId;
        }
        return Db.Query("SELECT id, provenance_json, deleted_at FROM applymind_records WHERE deleted_at IS NULL AND normalized_question = $n ORDER BY CASE status WHEN 'verified' THEN 0 ELSE 1 END", ("$n", normalized)).FirstOrDefault();
    }

    private bool LearnLongForm(JsonObject item, string question, string answer, string now, string status)
    {
        var key = Dek();
        var normalized = Questions.Canonicalize(question).Trim();
        var platform = item["platform"].AsString();
        var jobTitle = item["jobTitle"].AsString();
        var company = item["company"].AsString();
        var id = "kr_long_" + Sha($"{normalized}|{company}|{jobTitle}")[..24];
        var category = CategoryOf(item);
        var blob = Crypto.SealJson(key, answer);
        var existing = Db.Query("SELECT answer_blob, deleted_at, status FROM applymind_records WHERE id = $id", ("$id", id)).FirstOrDefault();
        var patternId = PatternIdFor(question, category, "long_form");
        UpsertPattern(patternId, category, normalized, now);
        if (existing is null)
        {
            InsertRecord(new RecordRow(id, null, patternId, question, normalized, category, "long_form", JsonUtil.Stringify(Strings(item["options"])), status,
                status == "accepted" ? Autofill : UserEntered, JobContext(platform, jobTitle, company), platform, now, null, blob, ControlOf(item["control"].AsString() ?? "textarea")), now);
            AddHistory(id, now, status == "accepted" ? "accepted" : "created", status, blob);
            return true;
        }
        var previous = Crypto.OpenJson<string>(key, Text(existing, "answer_blob")).Trim();
        if (existing["deleted_at"] is null && Text(existing, "status") == status && previous == answer.Trim())
            return false;
        Db.Exec("UPDATE applymind_records SET confirmed_at = $t, updated_at = $t, answer_blob = $b, deleted_at = NULL, status = $s WHERE id = $id",
            ("$t", now), ("$b", blob), ("$s", status), ("$id", id));
        if (previous != answer.Trim())
            AddHistory(id, now, status == "accepted" ? "accepted" : "corrected", status, blob);
        return true;
    }

    public void UndoLearn(JsonArray ids)
    {
        lock (_gate)
        {
            var now = JsonUtil.Now();
            foreach (var id in Strings(ids)) Db.Exec("UPDATE applymind_records SET deleted_at = $t, updated_at = $t WHERE id = $id", ("$t", now), ("$id", id));
        }
    }


    private bool ShouldAskAboutFact(string factKey) =>
        Db.Scalar("SELECT 1 FROM applymind_facts WHERE fact_key = $k", ("$k", factKey)) is null
        && Db.Scalar("SELECT 1 FROM applymind_proposals WHERE fact_key = $k AND status = 'proposed'", ("$k", factKey)) is null
        && Db.Scalar("SELECT 1 FROM applymind_fact_declines WHERE fact_key = $k", ("$k", factKey)) is null;

    public void DecideFact(JsonObject req)
    {
        lock (_gate)
        {
            var now = JsonUtil.Now();
            var factKey = req["factKey"].AsString() ?? "";
            if (req["accept"].AsBool() != true)
            {
                Db.Exec("INSERT INTO applymind_fact_declines(fact_key, at) VALUES ($k, $t) ON CONFLICT(fact_key) DO UPDATE SET at = excluded.at", ("$k", factKey), ("$t", now));
                return;
            }
            Db.Exec(@"INSERT INTO applymind_facts(id, fact_key, kind, label, country, source_answer_id, freshness_days, confirmed_at, device_id, value_blob)
                VALUES ($id, $k, $kind, $l, $c, NULL, NULL, $t, $d, $v)
                ON CONFLICT(fact_key) DO UPDATE SET value_blob = excluded.value_blob, confirmed_at = excluded.confirmed_at, label = excluded.label",
                ("$id", $"fact_{factKey}"), ("$k", factKey), ("$kind", req["kind"].AsString() ?? ""), ("$l", req["label"].AsString() ?? ""), ("$c", req["country"].AsString()),
                ("$t", now), ("$d", Db.DeviceId), ("$v", Crypto.SealJson(Dek(), req["value"].AsString() ?? "")));
            Db.Exec("UPDATE applymind_proposals SET status = 'confirmed' WHERE fact_key = $k AND status = 'proposed'", ("$k", factKey));
        }
    }

    public void ApproveWordings(JsonArray items)
    {
        lock (_gate)
        {
            foreach (var item in items.OfType<JsonObject>())
                Db.Exec("INSERT INTO applymind_fact_wordings(fact_key, normalized_question) VALUES ($f, $n) ON CONFLICT(fact_key, normalized_question) DO NOTHING",
                    ("$f", item["factKey"].AsString() ?? ""), ("$n", item["normalized"].AsString() ?? ""));
        }
    }

    private void RefreshNormalizedQuestions()
    {
        foreach (var r in Db.Query("SELECT id, original_question, normalized_question FROM applymind_records WHERE deleted_at IS NULL"))
        {
            var live = Questions.Canonicalize(Text(r, "original_question")).Trim();
            if (live.Length == 0 || live == Text(r, "normalized_question").Trim()) continue;
            Db.Exec("UPDATE applymind_records SET normalized_question = $n WHERE id = $id", ("$n", live), ("$id", Text(r, "id")));
        }
    }

    private bool SeedScrapedForms()
    {
        var stamp = FormScrape.Fingerprint();
        if (stamp.Length == 0) return false;
        if (Db.MetaGet("applymind.scrapedFixtures") == stamp && Db.MetaGet("applymind.scrapedSeed") == "3") return false;
        var fields = FormScrape.Load()
            .GroupBy(f => Questions.Canonicalize(f.Question).Trim(), StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(f => f.Options.Length).ThenByDescending(f => f.Legal).First())
            .ToList();
        var items = new List<JsonObject>();
        var facts = Db.Query("SELECT fact_key FROM applymind_facts").Select(r => Text(r, "fact_key")).ToHashSet(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            var catalog = Catalog.Match(field.Question);
            var factKey = catalog is null ? null : Plan.FactKeyForCatalog(catalog.Id);
            if (factKey is { Length: > 0 } && facts.Contains(factKey))
            {
                var wording = Questions.Canonicalize(field.Question).Trim();
                if (wording.Length > 0)
                    Db.Exec("INSERT INTO applymind_fact_wordings(fact_key, normalized_question) VALUES ($f, $n) ON CONFLICT(fact_key, normalized_question) DO NOTHING",
                        ("$f", factKey), ("$n", wording));
            }
            if ((field.Legal || FormScrape.IsLegal(field.Question, field.Options)) && !FormScrape.IsPrivacyConsent(field.Question)) continue;
            var exact = FindSavedAnswerExact(field.Question, Dek());
            var answer = exact ?? (catalog is null ? null : FindSavedAnswer(catalog.Prompt));
            if (string.IsNullOrWhiteSpace(answer)) continue;
            var choice = field.Control is "combobox" or "select" or "checkbox" or "radio";
            if (choice && field.Options.Length == 0 && exact is null) continue;
            var mapped = Questions.UnambiguousControlValue(field.Control, field.Options, answer);
            if (string.IsNullOrWhiteSpace(mapped)) continue;
            if (field.Options.Length > 0 && !field.Options.Contains(mapped, StringComparer.OrdinalIgnoreCase) && choice)
                continue;
            var options = new JsonArray();
            foreach (var option in field.Options) options.Add(option);
            items.Add(new JsonObject
            {
                ["question"] = field.Question,
                ["answer"] = mapped,
                ["control"] = field.Control,
                ["category"] = catalog?.Id ?? "general",
                ["options"] = options,
            });
        }
        var now = JsonUtil.Now();
        var accepted = AcceptFills(items, now);
        foreach (var item in items)
        {
            var question = item["question"].AsString() ?? "";
            var normalized = Questions.Canonicalize(question).Trim();
            var options = Strings(item["options"]);
            var control = ControlOf(item["control"].AsString());
            Db.Exec(@"UPDATE applymind_records SET control = $c, options_json = $o, updated_at = $t
                WHERE deleted_at IS NULL AND status = 'accepted' AND normalized_question = $n",
                ("$c", control), ("$o", JsonUtil.Stringify(options)), ("$t", now), ("$n", normalized));
        }
        CleanupScrapedMismatches(fields, now);
        Db.MetaSet("applymind.scrapedFixtures", stamp);
        Db.MetaSet("applymind.scrapedSeed", "3");
        if (accepted > 0) TrainIfNeeded(true);
        else TrainIfNeeded(true);
        return true;
    }

    private void CleanupScrapedMismatches(List<ScrapedField> fields, string now)
    {
        var key = Dek();
        var byQuestion = fields.GroupBy(f => Questions.Canonicalize(f.Question).Trim(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.Options.Length).First(), StringComparer.Ordinal);
        foreach (var r in Db.Query("SELECT id, original_question, normalized_question, control, options_json, answer_blob, status, provenance_json FROM applymind_records WHERE deleted_at IS NULL AND status = 'accepted'"))
        {
            var normalized = Text(r, "normalized_question").Trim();
            if (!byQuestion.TryGetValue(normalized, out var field) && !byQuestion.TryGetValue(Questions.Canonicalize(Text(r, "original_question")).Trim(), out field))
                continue;
            if (ProvenanceOf(r["provenance_json"])["kind"].AsString() != "autofill") continue;
            var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
            var mapped = Questions.UnambiguousControlValue(field.Control, field.Options, answer);
            var choice = field.Control is "combobox" or "select" or "checkbox" or "radio";
            var bad = ((field.Legal || FormScrape.IsLegal(field.Question, field.Options)) && !FormScrape.IsPrivacyConsent(field.Question))
                || (choice && field.Options.Length > 0 && (string.IsNullOrWhiteSpace(mapped) || !field.Options.Contains(mapped, StringComparer.OrdinalIgnoreCase)))
                || (Text(r, "original_question").Contains("reside in the location specified", StringComparison.OrdinalIgnoreCase)
                    && answer is not ("Yes" or "No" or "yes" or "no"));
            if (!bad) continue;
            Db.Exec("UPDATE applymind_records SET deleted_at = $t, updated_at = $t WHERE id = $id", ("$t", now), ("$id", Text(r, "id")));
        }
        foreach (var junk in new[] { "Cover Letter", "Resume/CV" })
        {
            var normalized = Questions.Canonicalize(junk).Trim();
            foreach (var r in Db.Query("SELECT id, answer_blob, provenance_json FROM applymind_records WHERE deleted_at IS NULL AND status = 'accepted' AND normalized_question = $n", ("$n", normalized)))
            {
                if (ProvenanceOf(r["provenance_json"])["kind"].AsString() != "autofill") continue;
                var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
                if (answer is "Yes" or "No" or "yes" or "no")
                    Db.Exec("UPDATE applymind_records SET deleted_at = $t, updated_at = $t WHERE id = $id", ("$t", now), ("$id", Text(r, "id")));
            }
        }
    }

    private string? FindSavedAnswer(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        if (normalized.Length == 0) return null;
        var key = Dek();
        foreach (var status in new[] { "verified", "accepted" })
        {
            var answers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in Db.Query("SELECT normalized_question, original_question, answer_blob FROM applymind_records WHERE deleted_at IS NULL AND status = $s AND question_type != 'long_form'", ("$s", status)))
            {
                var stored = Text(r, "normalized_question").Trim();
                var fromOriginal = Questions.Canonicalize(Text(r, "original_question")).Trim();
                if (stored != normalized && fromOriginal != normalized) continue;
                var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
                if (answer.Length > 0) answers.Add(answer);
            }
            if (answers.Count == 1) return answers.First();
            if (answers.Count > 1) return null;
        }
        var catalog = Catalog.Match(question);
        if (catalog is null) return null;
        foreach (var text in catalog.Aliases.Prepend(catalog.Prompt))
        {
            if (Questions.Canonicalize(text).Trim() == normalized) continue;
            var nested = FindSavedAnswerExact(text, key);
            if (!string.IsNullOrWhiteSpace(nested)) return nested;
        }
        var factKey = Plan.FactKeyForCatalog(catalog.Id);
        if (factKey is { Length: > 0 })
        {
            var blob = Db.Scalar("SELECT value_blob FROM applymind_facts WHERE fact_key = $k", ("$k", factKey))?.ToString();
            if (!string.IsNullOrEmpty(blob))
            {
                var value = Crypto.OpenText(key, blob).Trim();
                if (value.Length > 0) return value;
            }
        }
        return null;
    }

    private string? FindSavedAnswerExact(string question, byte[] key)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        if (normalized.Length == 0) return null;
        foreach (var status in new[] { "verified", "accepted" })
        {
            var answers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in Db.Query("SELECT normalized_question, original_question, answer_blob FROM applymind_records WHERE deleted_at IS NULL AND status = $s AND question_type != 'long_form'", ("$s", status)))
            {
                var stored = Text(r, "normalized_question").Trim();
                var fromOriginal = Questions.Canonicalize(Text(r, "original_question")).Trim();
                if (stored != normalized && fromOriginal != normalized) continue;
                var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
                if (answer.Length > 0) answers.Add(answer);
            }
            if (answers.Count == 1) return answers.First();
            if (answers.Count > 1) return null;
        }
        return null;
    }

    private void SeedCatalogWordings()
    {
        RefreshNormalizedQuestions();
        var facts = Db.Query("SELECT fact_key FROM applymind_facts").Select(r => Text(r, "fact_key")).ToHashSet(StringComparer.Ordinal);
        if (facts.Count == 0) return;
        foreach (var question in Catalog.Questions)
        {
            var factKey = Plan.FactKeyForCatalog(question.Id);
            if (factKey is null || !facts.Contains(factKey)) continue;
            foreach (var text in question.Aliases.Prepend(question.Prompt))
            {
                var normalized = Questions.Canonicalize(text).Trim();
                if (normalized.Length == 0) continue;
                Db.Exec("INSERT INTO applymind_fact_wordings(fact_key, normalized_question) VALUES ($f, $n) ON CONFLICT(fact_key, normalized_question) DO NOTHING",
                    ("$f", factKey), ("$n", normalized));
            }
        }
    }

    private void SeedPrivacyConsentAnswers()
    {
        var key = Dek();
        var items = new JsonArray();
        foreach (var question in new[]
        {
            "I agree to the privacy policy / data processing terms",
            "I agree that the company may store my data and contact me",
            "By submitting my personal data and CV, I agree that the company may store my data and contact me",
            "By submitting my personal data and CV, I agree that Infobip may store my data and contact me",
            "I agree that Infobip may store my data and contact me",
            "I agree to the privacy notice",
            "I agree to the privacy policy",
            "I have read and accept the Privacy and Cookie Notice",
            "I have read and accept the terms of the Privacy and Cookie Notice",
        })
        {
            if (!string.IsNullOrWhiteSpace(FindSavedAnswerExact(question, key))) continue;
            items.Add(new JsonObject
            {
                ["question"] = question,
                ["answer"] = "checked",
                ["control"] = "checkbox",
                ["category"] = "privacy_consent",
                ["options"] = new JsonArray(),
            });
        }
        if (items.Count == 0) return;
        if (AcceptFills(items.OfType<JsonObject>(), JsonUtil.Now()) > 0)
        {
            RegroupPatterns();
            TrainIfNeeded(true);
        }
    }

    private void RememberFactFill(JsonObject item, string question, string answer)
    {
        var factKey = item["factKey"].AsString();
        if (string.IsNullOrEmpty(factKey) || answer.Trim().Length == 0) return;
        if (Db.Scalar("SELECT 1 FROM applymind_facts WHERE fact_key = $k", ("$k", factKey)) is null) return;
        var normalized = Questions.Canonicalize(question).Trim();
        if (normalized.Length > 0)
            Db.Exec("INSERT INTO applymind_fact_wordings(fact_key, normalized_question) VALUES ($f, $n) ON CONFLICT(fact_key, normalized_question) DO NOTHING",
                ("$f", factKey), ("$n", normalized));
        if (item["optionsKey"].AsString() is { Length: > 0 } optionsKey)
            Db.Exec("INSERT INTO applymind_fact_choices(fact_key, options_key, choice) VALUES ($f, $o, $c) ON CONFLICT(fact_key, options_key) DO UPDATE SET choice = excluded.choice",
                ("$f", factKey), ("$o", optionsKey), ("$c", answer.Trim()));
    }

    private void ConfirmFact(string proposalId, string now) => Db.InTransaction(() =>
    {
        var row = Db.Query("SELECT * FROM applymind_proposals WHERE id = $id AND status = 'proposed'", ("$id", proposalId)).FirstOrDefault();
        if (row is null) return false;
        Db.Exec(@"INSERT INTO applymind_facts(id, fact_key, kind, label, country, source_answer_id, freshness_days, confirmed_at, device_id, value_blob)
            VALUES ($id, $k, $kind, $l, $c, $s, $f, $t, $d, $v)
            ON CONFLICT(fact_key) DO UPDATE SET value_blob = excluded.value_blob, confirmed_at = excluded.confirmed_at, source_answer_id = excluded.source_answer_id",
            ("$id", $"fact_{row["fact_key"]}"), ("$k", row["fact_key"]), ("$kind", row["kind"]), ("$l", row["label"]), ("$c", row["country"]), ("$s", row["source_answer_id"]),
            ("$f", row["freshness_days"]), ("$t", now), ("$d", Db.DeviceId), ("$v", row["value_blob"]));
        Db.Exec("UPDATE applymind_proposals SET status = 'confirmed' WHERE id = $id", ("$id", proposalId));
        return true;
    });


    public void Resolve(string id, string action, string? answer)
    {
        lock (_gate)
        {
            var now = JsonUtil.Now();
            if (!id.StartsWith("fp_", StringComparison.Ordinal))
            {
                ResolveReview(id, action, answer, now);
                TrainIfNeeded(true);
                return;
            }
            if (action == "delete")
            {
                Db.Exec("UPDATE applymind_proposals SET status = 'rejected' WHERE id = $id AND status = 'proposed'", ("$id", id));
                return;
            }
            if (action is "correct" or "replace" && !string.IsNullOrWhiteSpace(answer)
                && Db.Scalar("SELECT value_blob FROM applymind_proposals WHERE id = $id AND status = 'proposed'", ("$id", id))?.ToString() is { } blob)
            {
                var body = Crypto.OpenJson<JsonObject>(Dek(), blob);
                body["value"] = answer.Trim();
                Db.Exec("UPDATE applymind_proposals SET value_blob = $b WHERE id = $id", ("$b", Crypto.SealJson(Dek(), body)), ("$id", id));
            }
            ConfirmFact(id, now);
        }
    }

    private void ResolveReview(string id, string action, string? answer, string now)
    {
        var key = Dek();
        var review = Db.Query("SELECT * FROM applymind_reviews WHERE id = $id AND status = 'open'", ("$id", id)).FirstOrDefault()
                     ?? throw new InvalidOperationException("That review is no longer open.");
        var recordId = review["record_id"]?.ToString();
        var otherId = review["other_record_id"]?.ToString();
        var current = Crypto.OpenText(key, Text(review, "answer_blob"));
        var other = review["other_answer_blob"] is null ? null : Crypto.OpenText(key, Text(review, "other_answer_blob"));
        var chosen = (action switch { "correct" or "replace" => answer ?? "", "keep-incoming" => other ?? "", _ => current }).Trim();
        if (action is "correct" or "replace" && chosen.Length == 0) throw new InvalidOperationException("Type the answer to keep.");

        if (action == "delete" || (action == "keep-incoming" && string.IsNullOrEmpty(other) && string.IsNullOrEmpty(otherId)))
        {
            if (!string.IsNullOrEmpty(recordId)) DeleteRecord(recordId, current, now);
        }
        else if (action == "keep-both" && !string.IsNullOrEmpty(recordId))
        {
            SplitContexts(recordId, otherId, other, now);
        }
        else if (!string.IsNullOrEmpty(recordId) && action is "confirm" or "correct" or "keep-local" or "keep-incoming" or "replace")
        {
            if (Db.Scalar("SELECT provenance_json FROM applymind_records WHERE id = $id", ("$id", recordId)) is { } stored)
            {
                var previous = ProvenanceOf(stored);
                var provenance = new JsonObject
                {
                    ["kind"] = "user_entered",
                    ["sourceAnswerId"] = previous["sourceAnswerId"].AsString(),
                    ["catalogId"] = previous["catalogId"].AsString(),
                    ["factId"] = previous["factId"].AsString(),
                };
                SetVerified(recordId!, provenance.ToJson(), chosen, action is "confirm" or "keep-local" ? "confirmed" : "corrected", now);
            }
            if (!string.IsNullOrEmpty(otherId) && otherId != recordId) DeleteRecord(otherId, other ?? "", now);
        }
        CloseReview(id, now);
    }

    private void SetVerified(string id, string provenanceJson, string answer, string action, string now)
    {
        var blob = Crypto.SealJson(Dek(), answer);
        Db.Exec("UPDATE applymind_records SET status = 'verified', provenance_json = $p, answer_blob = $b, confirmed_at = $t, updated_at = $t, deleted_at = NULL WHERE id = $id",
            ("$p", provenanceJson), ("$b", blob), ("$t", now), ("$id", id));
        AddHistory(id, now, action, "verified", blob);
    }

    private void DeleteRecord(string id, string answer, string now)
    {
        var row = Db.Query("SELECT source_answer_id, pattern_id FROM applymind_records WHERE id = $id", ("$id", id)).FirstOrDefault();
        if (row is null) return;
        Db.Exec("UPDATE applymind_records SET deleted_at = $t, updated_at = $t WHERE id = $id", ("$t", now), ("$id", id));
        AddTombstone($"tomb_{row["source_answer_id"] ?? id}", row["source_answer_id"], row["pattern_id"], now);
        AddHistory(id, now, "deleted", "accepted", Crypto.SealJson(Dek(), answer));
        CloseReviewsForRecord(id, now);
    }

    private void SplitContexts(string recordId, string? otherId, string? otherAnswer, string now)
    {
        Db.Exec("UPDATE applymind_records SET context_json = $c, updated_at = $t WHERE id = $id", ("$c", JobContext("this-computer", null, null)), ("$t", now), ("$id", recordId));
        var otherContext = JobContext("other-computer", null, null);
        if (!string.IsNullOrEmpty(otherId) && Db.Scalar("SELECT id FROM applymind_records WHERE id = $id", ("$id", otherId)) != null)
        {
            Db.Exec("UPDATE applymind_records SET context_json = $c, status = 'verified', updated_at = $t WHERE id = $id", ("$c", otherContext), ("$t", now), ("$id", otherId));
            return;
        }
        if (string.IsNullOrEmpty(otherAnswer)) return;
        var row = Db.Query("SELECT * FROM applymind_records WHERE id = $id", ("$id", recordId)).FirstOrDefault();
        if (row is null) return;
        var normalized = Text(row, "normalized_question");
        InsertRecord(new RecordRow("kr_other_" + Sha(otherAnswer + normalized)[..16], null, Text(row, "pattern_id"), Text(row, "original_question"), normalized,
            Text(row, "category"), Text(row, "question_type"), Text(row, "options_json"), "verified", UserEntered, otherContext, "other-computer", now, null,
            Crypto.SealJson(Dek(), otherAnswer), ControlOf(row["control"]?.ToString())), now);
    }

    private void CloseReview(string id, string now) =>
        Db.Exec("UPDATE applymind_reviews SET status = 'resolved', resolved_at = $t WHERE id = $id", ("$t", now), ("$id", id));

    private void CloseReviewsForRecord(string recordId, string now) =>
        Db.Exec("UPDATE applymind_reviews SET status = 'resolved', resolved_at = $t WHERE status = 'open' AND (record_id = $id OR other_record_id = $id)", ("$t", now), ("$id", recordId));

    private void CloseReviewsForQuestion(string normalized, string now)
    {
        if (normalized.Trim().Length == 0) return;
        Db.Exec("UPDATE applymind_reviews SET status = 'resolved', resolved_at = $t WHERE status = 'open' AND normalized_question = $n", ("$t", now), ("$n", normalized.Trim()));
    }

    private void CloseStaleReviews()
    {
        var now = JsonUtil.Now();
        foreach (var review in Db.Query("SELECT id, record_id, other_record_id, normalized_question FROM applymind_reviews WHERE status = 'open'"))
        {
            var recordId = review["record_id"]?.ToString();
            var otherId = review["other_record_id"]?.ToString();
            var recordGone = !string.IsNullOrEmpty(recordId) && RecordDeletedOrMissing(recordId);
            var otherGone = !string.IsNullOrEmpty(otherId) && RecordDeletedOrMissing(otherId);
            if (recordGone || otherGone || IsProfileContactQuestion(Text(review, "normalized_question")))
                CloseReview(Text(review, "id"), now);
        }
    }

    private bool RecordDeletedOrMissing(string id)
    {
        var row = Db.Query("SELECT deleted_at FROM applymind_records WHERE id = $id", ("$id", id)).FirstOrDefault();
        return row is null || row["deleted_at"] != null;
    }

    private bool SyncProfileContacts(JsonObject? profile, string now)
    {
        if (profile is null) return false;
        var changed = false;
        changed |= UpsertProfileContact("Email", profile["email"].AsString(), now, "email address");
        changed |= UpsertProfileContact("Phone", profile["phone"].AsString(), now, "phone number", "mobile phone", "mobile number");
        changed |= UpsertProfileContact("Full name", profile["fullName"].AsString(), now, "name", "legal name");
        changed |= UpsertProfileContact("LinkedIn profile URL", profile["linkedinUrl"].AsString(), now, "linkedin", "linkedin url");
        changed |= UpsertProfileContact("GitHub URL", profile["githubUrl"].AsString(), now, "github", "github url");
        changed |= UpsertProfileContact("Location", FirstProfileValue(profile, "location", "city"), now, "current location", "location city");
        changed |= UpsertProfileContact("Street address", profile["streetAddress"].AsString(), now, "address", "street");
        changed |= UpsertProfileContact("City", profile["city"].AsString(), now);
        changed |= UpsertProfileContact("State", profile["state"].AsString(), now, "state province", "state/province");
        changed |= UpsertProfileContact("Postal code", profile["postalCode"].AsString(), now, "zip", "zip code");
        changed |= UpsertProfileContact("Country", profile["country"].AsString(), now, "country region", "country of residence");
        return changed;
    }

    private static string? FirstProfileValue(JsonObject profile, params string[] keys)
    {
        foreach (var key in keys)
            if (profile[key].AsString() is { Length: > 0 } value) return value;
        return null;
    }

    private bool UpsertProfileContact(string question, string? value, string now, params string[] aliases)
    {
        var answer = (value ?? "").Trim();
        if (answer.Length == 0) return false;
        var normalized = Questions.Canonicalize(question).Trim();
        var names = aliases.Prepend(normalized).Select(a => Questions.Canonicalize(a).Trim()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var key = Dek();
        var live = Db.Query("SELECT id, answer_blob, status, normalized_question FROM applymind_records WHERE deleted_at IS NULL")
            .Where(r => names.Contains(Text(r, "normalized_question").Trim(), StringComparer.Ordinal))
            .ToList();
        var changed = false;
        if (live.Count == 0)
        {
            var id = "pc_" + Sha(normalized)[..24];
            var blob = Crypto.SealJson(key, answer);
            var patternId = PatternIdFor(question, "general", "short_text");
            UpsertPattern(patternId, "general", normalized, now);
            InsertRecord(new RecordRow(id, null, patternId, question, normalized, "general", "short_text", "[]", "verified", UserEntered, GeneralContext, null, now, null, blob), now);
            AddHistory(id, now, "created", "verified", blob);
            changed = true;
        }
        else
        {
            foreach (var row in live)
            {
                var previous = Crypto.OpenJson<string>(key, Text(row, "answer_blob")).Trim();
                if (string.Equals(previous, answer, StringComparison.Ordinal) && Text(row, "status") == "verified") continue;
                SetVerified(Text(row, "id"), UserEntered, answer, "corrected", now);
                changed = true;
            }
        }
        foreach (var name in names) CloseReviewsForQuestion(name, now);
        return changed;
    }

    private void OpenConflict(string id, Dictionary<string, object?> record, string answer, string? otherAnswer, string otherOrigin, string now)
    {
        var normalized = Text(record, "normalized_question");
        if (Db.Scalar("SELECT id FROM applymind_reviews WHERE status = 'open' AND normalized_question = $n", ("$n", normalized)) != null) return;
        if (Db.Query("SELECT answer_blob, other_answer_blob FROM applymind_reviews WHERE id = $id", ("$id", id)).FirstOrDefault() is { } settled)
        {
            var key = Dek();
            var settledOther = settled["other_answer_blob"] is null ? null : Crypto.OpenText(key, Text(settled, "other_answer_blob")).Trim();
            if (Crypto.OpenText(key, Text(settled, "answer_blob")).Trim() == answer.Trim() && settledOther == otherAnswer?.Trim()) return;
            Db.Exec("DELETE FROM applymind_reviews WHERE id = $id", ("$id", id));
        }
        InsertReview(id, "conflict", record, answer, otherAnswer, otherAnswer is null ? null : GeneralContext, otherOrigin, now);
    }

    private void InsertReview(string id, string kind, Dictionary<string, object?> record, string answer, string? otherAnswer, string? otherContext, string? otherOrigin, string now)
    {
        var key = Dek();
        Db.Exec(@"INSERT INTO applymind_reviews(id, kind, status, normalized_question, question, record_id, other_record_id, answer_blob, other_answer_blob, context_json, other_context_json, origin, other_origin, created_at, resolved_at)
            VALUES ($id, $k, 'open', $n, $q, $r, NULL, $a, $oa, $c, $oc, 'This computer', $oo, $t, NULL)",
            ("$id", id), ("$k", kind), ("$n", record["normalized_question"]), ("$q", record["original_question"]), ("$r", record["id"]),
            ("$a", Crypto.SealJson(key, answer)), ("$oa", otherAnswer is null ? null : Crypto.SealJson(key, otherAnswer)),
            ("$c", ContextOf(record["context_json"]).ToJson()), ("$oc", otherContext), ("$oo", otherOrigin), ("$t", now));
    }


    public string SyncFromProfile(JsonObject? profile, ProfileSync mode, Func<string?>? backup = null, bool alreadyBackedUp = false)
    {
        lock (_gate)
        {
            var answers = profile?["approvedAnswers"] as JsonArray ?? [];
            Dek();
            if (Db.MetaGet("applymind.backupAt") is null && answers.Count > 0 && Count("SELECT COUNT(*) FROM applymind_records WHERE deleted_at IS NULL") == 0)
            {
                if (!alreadyBackedUp)
                {
                    if (backup is null) throw new InvalidOperationException("ApplyMind will not copy answers until the database has been backed up.");
                    if (backup() is { } path) Db.MetaSet("applymind.backupPath", path);
                }
                Db.MetaSet("applymind.backupAt", JsonUtil.Now());
            }
            var now = JsonUtil.Now();
            var plan = Plan.Migration(answers, now);
            var counts = Db.InTransaction(() => Apply(plan, mode, now));
            var contactsChanged = SyncProfileContacts(profile, now);
            CloseStaleReviews();
            SeedCatalogWordings();
            var scraped = SeedScrapedForms();
            var model = TrainIfNeeded(counts.Changed || contactsChanged || scraped).Model;
            if (model?["version"].AsString() is { } version) Db.MetaSet("applymind.trainedVersion", version);
            return $"ApplyMind migration: seen {plan.Records.Count}, created {counts.Created}, unchanged {counts.Unchanged}, edited {counts.Edited}, " +
                   $"proposals {counts.Proposals}, tierA {(model?["tierAUnlocked"].AsBool() == true ? "true" : "false")}";
        }
    }

    private sealed class Counts
    {
        public int Created, Unchanged, Edited, Proposals;
        public bool Changed;
    }

    private Counts Apply(MigrationPlan plan, ProfileSync mode, string now)
    {
        var key = Dek();
        var counts = new Counts();
        var existing = Db.Query(@"SELECT id, source_answer_id, answer_blob, deleted_at, pattern_id, original_question, normalized_question, status, provenance_json, context_json
            FROM applymind_records WHERE source_answer_id IS NOT NULL AND source_answer_id <> ''");
        var bySource = existing.ToDictionary(r => Text(r, "source_answer_id"));
        var seen = new HashSet<string>();

        foreach (var rec in plan.Records)
        {
            seen.Add(rec.SourceAnswerId);
            var blob = Crypto.SealJson(key, rec.Answer);
            var provenance = JsonUtil.Stringify(new { kind = "user_entered", sourceAnswerId = rec.SourceAnswerId, catalogId = rec.CatalogId, factId = (string?)null });
            UpsertPattern(rec.PatternId, rec.Category, rec.NormalizedQuestion, now);
            if (!bySource.TryGetValue(rec.SourceAnswerId, out var prev))
            {
                InsertRecord(new RecordRow(rec.Id, rec.SourceAnswerId, rec.PatternId, rec.OriginalQuestion, rec.NormalizedQuestion, rec.Category, rec.QuestionType,
                    rec.OptionsJson, "verified", provenance, GeneralContext, null, rec.AnsweredAt, rec.FreshnessDays, blob, ControlFromType(rec.QuestionType)), now);
                AddHistory(rec.Id, now, "created", "verified", blob);
                counts.Created++;
                counts.Changed = true;
                continue;
            }
            var id = Text(prev, "id");
            var current = Crypto.OpenJson<string>(key, Text(prev, "answer_blob"));
            var same = current.Trim() == rec.Answer.Trim();
            var deleted = prev["deleted_at"] != null;
            if (IsHeld(prev["provenance_json"]))
            {
                counts.Unchanged++;
                continue;
            }
            if (mode == ProfileSync.Preserve && Text(prev, "status") == "verified" && !deleted && !same
                && !IsProfileContactQuestion(rec.OriginalQuestion) && !IsProfileContactQuestion(rec.NormalizedQuestion))
            {
                OpenConflict($"cf_profile_{id}", prev, current, rec.Answer, "Imported profile", now);
                counts.Unchanged++;
                continue;
            }
            if (same && !deleted)
            {
                if (Text(prev, "original_question") != rec.OriginalQuestion || Text(prev, "normalized_question") != rec.NormalizedQuestion || Text(prev, "pattern_id") != rec.PatternId)
                {
                    Db.Exec("UPDATE applymind_records SET pattern_id = $p, original_question = $q, normalized_question = $n, updated_at = $t WHERE id = $id",
                        ("$p", rec.PatternId), ("$q", rec.OriginalQuestion), ("$n", rec.NormalizedQuestion), ("$t", now), ("$id", id));
                    counts.Changed = true;
                }
                counts.Unchanged++;
                continue;
            }
            Db.Exec(@"UPDATE applymind_records SET pattern_id = $p, original_question = $q, normalized_question = $n, category = $c, question_type = $qt, control = $ctl, options_json = $o,
                status = 'verified', provenance_json = $pr, context_json = $ctx, freshness_days = $f, answer_blob = $b, deleted_at = NULL, confirmed_at = $t, updated_at = $t WHERE id = $id",
                ("$p", rec.PatternId), ("$q", rec.OriginalQuestion), ("$n", rec.NormalizedQuestion), ("$c", rec.Category), ("$qt", rec.QuestionType), ("$ctl", ControlFromType(rec.QuestionType)), ("$o", rec.OptionsJson),
                ("$pr", provenance), ("$ctx", GeneralContext), ("$f", rec.FreshnessDays), ("$b", blob), ("$t", now), ("$id", id));
            AddHistory(id, now, deleted ? "restored" : "corrected", "verified", blob);
            if (!deleted) counts.Edited++;
            counts.Changed = true;
        }

        foreach (var row in existing)
        {
            if (seen.Contains(Text(row, "source_answer_id")) || row["deleted_at"] != null || IsHeld(row["provenance_json"])) continue;
            var id = Text(row, "id");
            if (mode == ProfileSync.Preserve && Text(row, "status") == "verified"
                && !IsProfileContactQuestion(Text(row, "original_question")) && !IsProfileContactQuestion(Text(row, "normalized_question")))
            {
                OpenConflict($"cf_missing_{id}", row, Crypto.OpenJson<string>(key, Text(row, "answer_blob")), null, "The other computer no longer has this saved answer", now);
                continue;
            }
            Db.Exec("UPDATE applymind_records SET deleted_at = $t, updated_at = $t WHERE id = $id", ("$t", now), ("$id", id));
            AddTombstone($"tomb_{row["source_answer_id"]}", row["source_answer_id"], row["pattern_id"], now);
            CloseReviewsForRecord(id, now);
            counts.Changed = true;
        }

        var confirmed = Db.Query("SELECT fact_key FROM applymind_facts").Select(r => Text(r, "fact_key")).ToHashSet();
        var closed = Db.Query("SELECT id, value_blob FROM applymind_proposals WHERE status <> 'proposed'")
            .ToDictionary(r => Text(r, "id"), r => Crypto.OpenText(key, Text(r, "value_blob")).Trim());
        var proposals = plan.Proposals.Where(p => !confirmed.Contains(p.FactKey) && closed.GetValueOrDefault(p.Id) != p.Value.Trim()).ToList();
        static string Snapshot(IEnumerable<(string Key, string Value)> rows) => string.Join('|', rows.Select(r => $"{r.Key}={r.Value.Trim()}").Order(StringComparer.Ordinal));
        if (Snapshot(ReadProposals().Select(p => (p.FactKey, p.Value))) != Snapshot(proposals.Select(p => (p.FactKey, p.Value))))
        {
            Db.Exec("DELETE FROM applymind_proposals WHERE status = 'proposed'");
            foreach (var p in proposals)
            {
                Db.Exec(@"INSERT OR REPLACE INTO applymind_proposals(id, fact_key, kind, label, country, source_answer_id, freshness_days, status, value_blob, created_at)
                    VALUES ($id, $k, $kind, $l, $c, $s, $f, 'proposed', $v, $t)",
                    ("$id", p.Id), ("$k", p.FactKey), ("$kind", p.Kind), ("$l", p.Label), ("$c", p.Country), ("$s", p.SourceAnswerId), ("$f", p.FreshnessDays),
                    ("$v", Crypto.SealJson(key, new { question = p.Question, value = p.Value })), ("$t", now));
            }
            counts.Changed = true;
        }
        counts.Proposals = proposals.Count;
        return counts;
    }

    public int HoldFillerRecords(Func<string?>? backup = null)
    {
        lock (_gate)
        {
            var waiting = Db.Query("SELECT * FROM applymind_records WHERE deleted_at IS NULL")
                .Where(r => HeldQuestions.Contains(Text(r, "original_question")) && !(Text(r, "status") == "accepted" && IsHeld(r["provenance_json"])))
                .ToList();
            if (waiting.Count == 0) return 0;
            backup?.Invoke();
            var key = Dek();
            var now = JsonUtil.Now();
            foreach (var row in waiting)
            {
                var id = Text(row, "id");
                var answer = Crypto.OpenJson<string>(key, Text(row, "answer_blob"));
                var provenance = JsonUtil.Stringify(new
                {
                    kind = "autofill",
                    sourceAnswerId = row["source_answer_id"]?.ToString(),
                    catalogId = ProvenanceOf(row["provenance_json"])["catalogId"].AsString(),
                    factId = (string?)null,
                    review = "pending",
                });
                Db.Exec("UPDATE applymind_records SET status = 'accepted', provenance_json = $p, updated_at = $t WHERE id = $id", ("$p", provenance), ("$t", now), ("$id", id));
                AddHistory(id, now, "held", "accepted", Crypto.SealJson(key, answer));
                var reviewId = "rv_" + Sha(id)[..24];
                if (Db.Scalar("SELECT id FROM applymind_reviews WHERE id = $id", ("$id", reviewId)) is null)
                    InsertReview(reviewId, "review", row, answer, null, null, null, now);
            }
            return waiting.Count;
        }
    }


    public JsonObject ExportSection(string appVersion, bool? autoFill)
    {
        lock (_gate) return Transfer.ReadSection(Db, Dek(), appVersion, autoFill);
    }

    public PreparedImport PrepareImport(JsonObject section)
    {
        lock (_gate)
        {
            var incoming = Transfer.VerifySection(section);
            var key = Dek();
            var merged = Transfer.MergeKnowledge(Transfer.ReadSection(Db, key, "", null), incoming);
            return new PreparedImport(
                new ImportReport(merged["added"].AsInt(), merged["merged"].AsInt(), merged["skipped"].AsInt(), merged["conflicts"].AsInt()),
                () => Transfer.WriteMerged(Db, merged, key),
                () => { lock (_gate) TrainIfNeeded(true); });
        }
    }

    public sealed record ImportReport(int Added, int Merged, int Skipped, int Conflicts);
    public sealed record PreparedImport(ImportReport Report, Action Write, Action Retrain);


    private (JsonObject? Model, bool Ran, bool Activated) TrainIfNeeded(bool changed)
    {
        CleanupUnfitFoundAnswers();
        var regrouped = RegroupPatterns();
        var current = ActiveModel();
        if (!changed && !regrouped && current != null) return (current, false, false);
        var records = Db.Query(@"SELECT id, pattern_id, category, question_type, normalized_question, original_question
            FROM applymind_records WHERE deleted_at IS NULL AND status IN ('verified', 'accepted')").Select(r => new TrainingRecord(
            Text(r, "id"), Text(r, "pattern_id"), Text(r, "category"), Text(r, "question_type"), Text(r, "normalized_question"), Text(r, "original_question"))).ToList();
        if (records.Count == 0) return (current, false, false);
        var bundle = Train.TrainFromRecords(records, JsonUtil.Now(), current?["version"].AsString());
        var activate = Train.ShouldActivate(current, bundle);
        Db.InTransaction(() =>
        {
            if (activate) Db.Exec("UPDATE applymind_models SET active = 0 WHERE active = 1");
            Db.Exec(@"INSERT INTO applymind_models(version, trained_at, active, records, patterns, held_out_patterns, tier_a_unlocked, artifact_json)
                VALUES ($v, $t, $on, $r, $p, $h, $u, $a)
                ON CONFLICT(version) DO UPDATE SET active = excluded.active, artifact_json = excluded.artifact_json, trained_at = excluded.trained_at,
                  records = excluded.records, patterns = excluded.patterns, held_out_patterns = excluded.held_out_patterns, tier_a_unlocked = excluded.tier_a_unlocked",
                ("$v", bundle["version"].AsString()), ("$t", bundle["trainedAt"].AsString()), ("$on", activate ? 1 : 0), ("$r", bundle["records"].AsInt()),
                ("$p", bundle["patterns"].AsInt()), ("$h", bundle["heldOutPatterns"].AsInt()), ("$u", bundle["tierAUnlocked"].AsBool() == true ? 1 : 0), ("$a", bundle.ToJson()));
            return 0;
        });
        Db.MetaSet("applymind.lastTrainActivated", activate ? "1" : "0");
        if (activate && bundle["version"].AsString() is { } version) Db.MetaSet("applymind.trainedVersion", version);
        return (activate ? bundle : current, true, activate);
    }

    private string PatternIdFor(string question, string category, string questionType)
    {
        var rows = Db.Query("SELECT id, pattern_id, category, question_type, normalized_question, original_question FROM applymind_records WHERE deleted_at IS NULL");
        var existing = rows.Select(r => (Text(r, "pattern_id"), Text(r, "category"), Text(r, "original_question")));
        var resolved = Patterns.Resolve(question, category, questionType, existing);
        if (resolved.StartsWith("catalog:", StringComparison.Ordinal) || resolved.StartsWith("long:", StringComparison.Ordinal)) return resolved;
        if (rows.Any(r => Text(r, "pattern_id") == resolved)) return resolved;
        return RankedPattern(question, category, questionType, rows) ?? resolved;
    }

    private string? RankedPattern(string question, string category, string questionType, List<Dictionary<string, object?>> rows)
    {
        if (Patterns.FamilyWordCount(question) <= 1) return null;
        var model = ActiveModel();
        var query = new TrainingRecord("query", "query", category, questionType, Questions.Canonicalize(question), question);
        TrainingRecord? best = null;
        var bestScore = 0d;
        foreach (var row in rows)
        {
            if (Text(row, "question_type") == "long_form") continue;
            var original = Text(row, "original_question");
            if (Patterns.FamilyWordCount(original) <= 1) continue;
            var candidate = new TrainingRecord(Text(row, "id"), Text(row, "pattern_id"), Text(row, "category"), Text(row, "question_type"), Text(row, "normalized_question"), original);
            var score = Train.ScorePair(model, query, candidate);
            if (score < 0.62 && !CompatibleQuestions(question, original) && !Patterns.SameQuestion(question, original)) continue;
            if (best is null || score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }
        return best != null && bestScore >= 0.55 ? best.PatternId : null;
    }

    private bool RegroupPatterns()
    {
        var rows = Db.Query("SELECT id, category, original_question, normalized_question, question_type, pattern_id FROM applymind_records WHERE deleted_at IS NULL");
        if (rows.Count == 0) return false;
        var assigned = Patterns.Assign(rows.Select(r => new Patterns.Item(
            Text(r, "id"), Text(r, "category"), Text(r, "original_question"), Text(r, "normalized_question"), Text(r, "question_type"))).ToList());
        var members = rows.GroupBy(r => Text(r, "pattern_id"), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var now = JsonUtil.Now();
        var changed = false;
        foreach (var row in rows)
        {
            var id = Text(row, "id");
            if (!assigned.TryGetValue(id, out var patternId)) continue;
            var previous = Text(row, "pattern_id");
            var assignedAlone = assigned.Count(kv => kv.Value == patternId) <= 1;
            if (assignedAlone
                && !patternId.StartsWith("catalog:", StringComparison.Ordinal) && !patternId.StartsWith("long:", StringComparison.Ordinal)
                && members.TryGetValue(previous, out var group) && group.Count > 1
                && group.Any(other => Text(other, "id") != id && Patterns.SameQuestion(Text(row, "original_question"), Text(other, "original_question"))))
                patternId = previous;
            else if (assignedAlone
                && !patternId.StartsWith("catalog:", StringComparison.Ordinal) && !patternId.StartsWith("long:", StringComparison.Ordinal)
                && members.TryGetValue(previous, out group) && group.Count > 1
                && Patterns.FamilyWordCount(Text(row, "original_question")) > 1
                && RankedPattern(Text(row, "original_question"), Text(row, "category"), Text(row, "question_type"), rows.Where(r => Text(r, "id") != id).ToList()) == previous)
                patternId = previous;
            if (patternId == previous) continue;
            Db.Exec("UPDATE applymind_records SET pattern_id = $p, updated_at = $t WHERE id = $id", ("$p", patternId), ("$t", now), ("$id", id));
            UpsertPattern(patternId, Text(row, "category"), Text(row, "normalized_question"), now);
            changed = true;
        }
        if (changed) Db.MetaSet("applymind.patternsGrouped", "3");
        return changed;
    }

    private JsonObject? ActiveModel() =>
        JsonUtil.ParseNode(Db.Scalar("SELECT artifact_json FROM applymind_models WHERE active = 1 ORDER BY trained_at DESC LIMIT 1")?.ToString()) as JsonObject;


    private sealed record RecordRow(string Id, string? SourceAnswerId, string PatternId, string Question, string Normalized, string Category, string Type, string OptionsJson,
        string Status, string ProvenanceJson, string ContextJson, string? Platform, string AnsweredAt, int? FreshnessDays, string Blob, string Control = "text");

    private void InsertRecord(RecordRow r, string now) => Db.Exec(@"INSERT INTO applymind_records(id, source_answer_id, device_id, pattern_id, original_question, normalized_question,
            category, question_type, control, options_json, status, provenance_json, context_json, platform, answered_at, confirmed_at, freshness_days, answer_blob, deleted_at, created_at, updated_at)
            VALUES ($id, $s, $d, $p, $q, $n, $c, $qt, $ctl, $o, $st, $pr, $ctx, $pl, $a, $a, $f, $b, NULL, $t, $t)",
        ("$id", r.Id), ("$s", r.SourceAnswerId), ("$d", Db.DeviceId), ("$p", r.PatternId), ("$q", r.Question), ("$n", r.Normalized), ("$c", r.Category), ("$qt", r.Type),
        ("$ctl", ControlOf(r.Control)), ("$o", r.OptionsJson), ("$st", r.Status), ("$pr", r.ProvenanceJson), ("$ctx", r.ContextJson), ("$pl", r.Platform), ("$a", r.AnsweredAt), ("$f", r.FreshnessDays), ("$b", r.Blob), ("$t", now));

    private void UpsertPattern(string id, string category, string normalized, string now) =>
        Db.Exec(@"INSERT INTO applymind_patterns(id, category, normalized, created_at, device_id) VALUES ($id, $c, $n, $t, $d)
            ON CONFLICT(id) DO UPDATE SET normalized = excluded.normalized, category = excluded.category",
            ("$id", id), ("$c", category), ("$n", normalized), ("$t", now), ("$d", Db.DeviceId));

    private void AddHistory(string recordId, string at, string action, string status, string blob) =>
        Db.Exec("INSERT INTO applymind_history(id, record_id, at, device_id, action, status, answer_blob) VALUES ($id, $r, $t, $d, $a, $s, $b)",
            ("$id", Guid.NewGuid().ToString()), ("$r", recordId), ("$t", at), ("$d", Db.DeviceId), ("$a", action), ("$s", status), ("$b", blob));

    private void AddTombstone(string id, object? sourceAnswerId, object? patternId, string now) =>
        Db.Exec(@"INSERT INTO applymind_tombstones(id, source_answer_id, pattern_id, deleted_at, device_id) VALUES ($id, $s, $p, $t, $d)
            ON CONFLICT(id) DO UPDATE SET deleted_at = excluded.deleted_at",
            ("$id", id), ("$s", sourceAnswerId), ("$p", patternId), ("$t", now), ("$d", Db.DeviceId));

    private int Count(string sql) => Convert.ToInt32(Db.Scalar(sql) ?? 0);
    private static string Text(Dictionary<string, object?> row, string column) => row[column]?.ToString() ?? "";
    private static string[] Strings(JsonNode? list) => (list as JsonArray)?.Select(x => x.AsString() ?? "").ToArray() ?? [];
    private static string CategoryOf(JsonObject item) => item["category"].AsString() is { Length: > 0 } c ? c : "general";
    private static string ControlOf(string? control) => control is "text" or "textarea" or "select" or "combobox" or "radio" or "checkbox" ? control : "text";
    private static string ControlFromType(string type) => type switch
    {
        "dropdown" => "select",
        "yes_no" or "multiple_choice" => "radio",
        "long_form" => "textarea",
        _ => "text",
    };
    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string JobContext(string? platform, string? jobTitle, string? location) => JsonUtil.Stringify(new
    {
        platform,
        jobTitle,
        skills = Array.Empty<string>(),
        location,
        remote = (string?)null,
        seniority = (string?)null,
        employmentType = (string?)null,
        scope = "job",
    });

    private static bool IsHeld(object? provenanceJson) => ProvenanceOf(provenanceJson)["review"].AsString() == "pending";

    internal static JsonObject ProvenanceOf(object? json) =>
        TryParse(json) is { } o && o["kind"].AsString() != null ? o : JsonNode.Parse(Autofill)!.AsObject();

    internal static JsonObject ContextOf(object? json) =>
        TryParse(json) is { } o && o["scope"].AsString() is "general" or "job" ? o : JsonNode.Parse(GeneralContext)!.AsObject();

    private static JsonObject? TryParse(object? json)
    {
        try { return JsonUtil.ParseNode(json?.ToString()) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
