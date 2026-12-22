using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.ApplyMind;

/// <summary>What to do with a stored answer that differs from the profile.</summary>
internal enum ProfileSync
{
    /// <summary>The person just saved the profile, so the profile is right.</summary>
    Correct,
    /// <summary>Startup or an import. A verified answer is kept and the difference is opened as a conflict to review.</summary>
    Preserve,
}

/// <summary>
/// The encrypted knowledge store: electron/applymind/service.ts, repository.ts and exchange.ts.
/// Calls may come from background threads. Each public method runs alone.
/// </summary>
internal sealed class Service(Func<Store> store, string keyFile)
{
    private const string UserEntered = """{"kind":"user_entered","sourceAnswerId":null,"catalogId":null,"factId":null}""";
    private const string Autofill = """{"kind":"autofill","sourceAnswerId":null,"catalogId":null,"factId":null}""";
    private const string GeneralContext = """{"platform":null,"jobTitle":null,"skills":[],"location":null,"remote":null,"seniority":null,"employmentType":null,"scope":"general"}""";

    /// <summary>Questions the filler once saved as verified. They stay accepted until the person confirms or corrects them.</summary>
    private static readonly HashSet<string> HeldQuestions =
    [
        "I am a Military or Veteran Spouse",
        "What is your minimum salary requirement?* What is your minimum salary requirement?",
        "- A person of Cuban, Mexican, Puerto Rican, South or Central American, or other Spanish culture or origin regardless of race.White (Not ) - A person having orig",
        "Veteran Status",
        "Are you now or will you in the future require sponsorship or other employer support to secure or maintain authorization to work in the United States? [“Other em",
        "Are you authorized to work lawfully in the United States for Dandy? This job has application limitsPlease note that cand",
        "Linkedin",
        "Are you authorized to work lawfully in the United States for Dandy?",
        "If you were referred by a Current Employee, please list their name. If this is not applicable, please list N/A.",
        "Security Tool Experience:",
        "Years of Experience:",
        "Do you have the unrestricted right to work in the United States?",
        "Desired salary",
    ];

    private readonly object _gate = new();
    private byte[]? _dek;

    private Store Db => store();
    private byte[] Dek() => _dek ??= Crypto.LoadOrCreateDek(keyFile);

    // ---- Reading ---------------------------------------------------------------------------------------

    public object Status()
    {
        lock (_gate)
        {
            var model = ActiveModel();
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
                backupAt = Db.MetaGet("applymind.backupAt"),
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

    /// <summary>A verified answer for exactly this question, or null. A question waiting for review is not filled.</summary>
    public string? Exact(JsonObject query)
    {
        lock (_gate)
        {
            var normalized = Questions.Canonicalize(query["question"].AsString() ?? "").Trim();
            if (normalized.Length == 0 || BlockedQuestions().Contains(normalized)) return null;
            var key = Dek();
            var live = query["context"] as JsonObject;
            var answers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in Db.Query("SELECT normalized_question, answer_blob, context_json FROM applymind_records WHERE deleted_at IS NULL AND status = 'verified' AND question_type != 'long_form'"))
            {
                if (Text(r, "normalized_question").Trim() != normalized) continue;
                var context = ContextOf(r["context_json"]);
                if (!Questions.ContextsCompatible(context["scope"].AsString() ?? "general", context["platform"].AsString(), context["jobTitle"].AsString(),
                        live?["scope"].AsString(), live?["platform"].AsString(), live?["jobTitle"].AsString())) continue;
                var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
                if (answer.Length > 0) answers.Add(answer);
            }
            return answers.Count == 1
                ? Questions.UnambiguousControlValue(query["control"].AsString() ?? "text", Strings(query["options"]), answers.First())
                : null;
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
        lock (_gate) return BlockedQuestions().ToList();
    }

    private HashSet<string> BlockedQuestions()
    {
        var found = Db.Query("SELECT normalized_question FROM applymind_reviews WHERE status = 'open'").Select(r => Text(r, "normalized_question").Trim()).ToHashSet();
        foreach (var r in Db.Query("SELECT normalized_question, provenance_json FROM applymind_records WHERE deleted_at IS NULL"))
            if (IsHeld(r["provenance_json"])) found.Add(Text(r, "normalized_question").Trim());
        return found;
    }

    public object FillContext()
    {
        lock (_gate)
        {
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
            // Verified last, so a confirmed text replaces an accepted one for the same question.
            foreach (var status in new[] { "accepted", "verified" })
                foreach (var r in Db.Query("SELECT normalized_question, answer_blob FROM applymind_records WHERE deleted_at IS NULL AND status = $s AND question_type = 'long_form'", ("$s", status)))
                    drafts[Text(r, "normalized_question")] = Crypto.OpenJson<string>(key, Text(r, "answer_blob"));
            return new { facts, drafts };
        }
    }

    // ---- Learning from a page --------------------------------------------------------------------------

    /// <summary>Stores fills the person did not approve. Never verified. Skips a question that already has a verified answer.</summary>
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
                if (Db.Scalar("SELECT id FROM applymind_records WHERE deleted_at IS NULL AND status = 'verified' AND normalized_question = $n", ("$n", normalized)) != null) continue;
                var id = "ac_" + Sha(normalized)[..24];
                var blob = Crypto.SealJson(key, answer);
                var control = item["control"].AsString() is "text" or "textarea" or "select" or "combobox" or "radio" or "checkbox" ? item["control"].AsString()! : "text";
                var category = CategoryOf(item);
                var options = Strings(item["options"]);
                var type = Questions.QuestionTypeOf(category, control, answer, options, question);
                var existing = Db.Query("SELECT answer_blob, deleted_at FROM applymind_records WHERE id = $id", ("$id", id)).FirstOrDefault();
                UpsertPattern(id, category, normalized, now);
                if (existing is null)
                {
                    InsertRecord(new RecordRow(id, null, id, question, normalized, category, type, JsonUtil.Stringify(options), "accepted", Autofill, GeneralContext, null, now, null, blob), now);
                }
                else
                {
                    if (existing["deleted_at"] is null && Crypto.OpenJson<string>(key, Text(existing, "answer_blob")).Trim() == answer) continue;
                    Db.Exec(@"UPDATE applymind_records SET original_question = $q, normalized_question = $n, category = $c, question_type = $qt,
                        options_json = $o, status = 'accepted', provenance_json = $p, answer_blob = $b, deleted_at = NULL, updated_at = $t WHERE id = $id",
                        ("$q", question), ("$n", normalized), ("$c", category), ("$qt", type), ("$o", JsonUtil.Stringify(options)), ("$p", Autofill), ("$b", blob), ("$t", now), ("$id", id));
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
            var now = JsonUtil.Now();
            var all = items.OfType<JsonObject>().ToList();
            bool IsAccepted(JsonObject i) => i["kind"].AsString() == "accepted";
            bool IsLong(JsonObject i) => i["longForm"].AsBool() == true;
            AcceptFills(all.Where(i => IsAccepted(i) && !IsLong(i)), now);

            var profileAnswers = new List<object>();
            var longFormIds = new List<string>();
            var prompts = new List<object>();
            var changed = false;
            foreach (var item in all)
            {
                var question = item["question"].AsString() ?? "";
                var answer = item["answer"].AsString() ?? "";
                var factKey = item["factKey"].AsString();
                var demographic = factKey != null && new[] { "eeo.gender", "eeo.race", "eeo.pronouns" }.Any(p => factKey.StartsWith(p, StringComparison.Ordinal));
                if (demographic && !learnDemographics) continue;
                if (IsLong(item))
                {
                    longFormIds.Add(LearnLongForm(item, question, answer, now, IsAccepted(item) ? "accepted" : "verified"));
                    changed |= !IsAccepted(item);
                    continue;
                }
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

    /// <summary>An answer given on a page resolves an open review or held record for the same question.</summary>
    private bool ReleaseQuestion(string question, string answer, string now)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        var review = Db.Query("SELECT id, record_id FROM applymind_reviews WHERE status = 'open' AND normalized_question = $n", ("$n", normalized)).FirstOrDefault();
        var recordId = review?["record_id"]?.ToString();
        var row = string.IsNullOrEmpty(recordId)
            ? Db.Query("SELECT id, provenance_json FROM applymind_records WHERE deleted_at IS NULL AND normalized_question = $n", ("$n", normalized)).FirstOrDefault()
            : Db.Query("SELECT id, provenance_json FROM applymind_records WHERE id = $id", ("$id", recordId)).FirstOrDefault();
        if (row is null || (review is null && !IsHeld(row["provenance_json"]))) return false;
        SetVerified(Text(row, "id"), UserEntered, answer, "corrected", now);
        if (review != null) CloseReview(Text(review, "id"), now);
        return true;
    }

    private string LearnLongForm(JsonObject item, string question, string answer, string now, string status)
    {
        var key = Dek();
        var normalized = Questions.Canonicalize(question).Trim();
        var platform = item["platform"].AsString();
        var jobTitle = item["jobTitle"].AsString();
        var company = item["company"].AsString();
        var id = "kr_long_" + Sha($"{normalized}|{company}|{jobTitle}")[..24];
        var category = CategoryOf(item);
        var blob = Crypto.SealJson(key, answer);
        var existing = Db.Query("SELECT answer_blob FROM applymind_records WHERE id = $id", ("$id", id)).FirstOrDefault();
        UpsertPattern(id, category, normalized, now);
        if (existing is null)
        {
            InsertRecord(new RecordRow(id, null, id, question, normalized, category, "long_form", JsonUtil.Stringify(Strings(item["options"])), status,
                status == "accepted" ? Autofill : UserEntered, JobContext(platform, jobTitle, company), platform, now, null, blob), now);
            AddHistory(id, now, status == "accepted" ? "accepted" : "created", status, blob);
            return id;
        }
        Db.Exec("UPDATE applymind_records SET confirmed_at = $t, updated_at = $t, answer_blob = $b, deleted_at = NULL, status = $s WHERE id = $id",
            ("$t", now), ("$b", blob), ("$s", status), ("$id", id));
        if (Crypto.OpenJson<string>(key, Text(existing, "answer_blob")).Trim() != answer.Trim())
            AddHistory(id, now, status == "accepted" ? "accepted" : "corrected", status, blob);
        return id;
    }

    public void UndoLearn(JsonArray ids)
    {
        lock (_gate)
        {
            var now = JsonUtil.Now();
            foreach (var id in Strings(ids)) Db.Exec("UPDATE applymind_records SET deleted_at = $t, updated_at = $t WHERE id = $id", ("$t", now), ("$id", id));
        }
    }

    // ---- Facts -----------------------------------------------------------------------------------------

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

    // ---- Reviews and conflicts -------------------------------------------------------------------------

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
    }

    /// <summary>"Keep both": each answer now applies only to jobs from its own computer.</summary>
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
            Crypto.SealJson(Dek(), otherAnswer)), now);
    }

    private void CloseReview(string id, string now) =>
        Db.Exec("UPDATE applymind_reviews SET status = 'resolved', resolved_at = $t WHERE id = $id", ("$t", now), ("$id", id));

    /// <summary>
    /// Opens a conflict unless this question already has an open review. The profile is compared at every start, so a
    /// conflict the person already settled must not come back while both answers are still the same.
    /// </summary>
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

    // ---- Keeping up with the profile -------------------------------------------------------------------

    /// <summary>
    /// Copies saved screening answers into the knowledge store and returns the line for the log.
    /// The first copy waits for a backup. Profile facts stay proposals until the person confirms them.
    /// </summary>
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
            var model = TrainIfNeeded(counts.Changed).Model;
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
                    rec.OptionsJson, "verified", provenance, GeneralContext, null, rec.AnsweredAt, rec.FreshnessDays, blob), now);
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
            if (mode == ProfileSync.Preserve && Text(prev, "status") == "verified" && !deleted && !same)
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
            Db.Exec(@"UPDATE applymind_records SET pattern_id = $p, original_question = $q, normalized_question = $n, category = $c, question_type = $qt, options_json = $o,
                status = 'verified', provenance_json = $pr, context_json = $ctx, freshness_days = $f, answer_blob = $b, deleted_at = NULL, confirmed_at = $t, updated_at = $t WHERE id = $id",
                ("$p", rec.PatternId), ("$q", rec.OriginalQuestion), ("$n", rec.NormalizedQuestion), ("$c", rec.Category), ("$qt", rec.QuestionType), ("$o", rec.OptionsJson),
                ("$pr", provenance), ("$ctx", GeneralContext), ("$f", rec.FreshnessDays), ("$b", blob), ("$t", now), ("$id", id));
            AddHistory(id, now, deleted ? "restored" : "corrected", "verified", blob);
            if (!deleted) counts.Edited++;
            counts.Changed = true;
        }

        foreach (var row in existing)
        {
            if (seen.Contains(Text(row, "source_answer_id")) || row["deleted_at"] != null || IsHeld(row["provenance_json"])) continue;
            var id = Text(row, "id");
            if (mode == ProfileSync.Preserve && Text(row, "status") == "verified")
            {
                OpenConflict($"cf_missing_{id}", row, Crypto.OpenJson<string>(key, Text(row, "answer_blob")), null, "The other computer no longer has this saved answer", now);
                continue;
            }
            Db.Exec("UPDATE applymind_records SET deleted_at = $t, updated_at = $t WHERE id = $id", ("$t", now), ("$id", id));
            // Without this an older export would bring the removed answer back.
            AddTombstone($"tomb_{row["source_answer_id"]}", row["source_answer_id"], row["pattern_id"], now);
            counts.Changed = true;
        }

        var confirmed = Db.Query("SELECT fact_key FROM applymind_facts").Select(r => Text(r, "fact_key")).ToHashSet();
        // A fact the person turned down is offered again only after its answer changes.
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

    /// <summary>Turns answers the filler once wrote as verified into review items. Backs up first, and only when a row will change.</summary>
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

    // ---- Export and import -----------------------------------------------------------------------------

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
                // No lock: this runs inside the import's database transaction, which already keeps other threads out.
                () => Transfer.WriteMerged(Db, merged, key),
                () => { lock (_gate) TrainIfNeeded(true); });
        }
    }

    public sealed record ImportReport(int Added, int Merged, int Skipped, int Conflicts);
    public sealed record PreparedImport(ImportReport Report, Action Write, Action Retrain);

    // ---- Training --------------------------------------------------------------------------------------

    private (JsonObject? Model, bool Ran) TrainIfNeeded(bool changed)
    {
        var current = ActiveModel();
        if (!changed && current != null) return (current, false);
        var key = Dek();
        var records = Db.Query(@"SELECT id, pattern_id, category, question_type, normalized_question, original_question
            FROM applymind_records WHERE deleted_at IS NULL AND status = 'verified'").Select(r => new TrainingRecord(
            Text(r, "id"), Text(r, "pattern_id"), Text(r, "category"), Text(r, "question_type"), Text(r, "normalized_question"), Text(r, "original_question"))).ToList();
        if (records.Count == 0) return (current, false);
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
        return (activate ? bundle : current, true);
    }

    private JsonObject? ActiveModel() =>
        JsonUtil.ParseNode(Db.Scalar("SELECT artifact_json FROM applymind_models WHERE active = 1 ORDER BY trained_at DESC LIMIT 1")?.ToString()) as JsonObject;

    // ---- Rows ------------------------------------------------------------------------------------------

    private sealed record RecordRow(string Id, string? SourceAnswerId, string PatternId, string Question, string Normalized, string Category, string Type, string OptionsJson,
        string Status, string ProvenanceJson, string ContextJson, string? Platform, string AnsweredAt, int? FreshnessDays, string Blob);

    private void InsertRecord(RecordRow r, string now) => Db.Exec(@"INSERT INTO applymind_records(id, source_answer_id, device_id, pattern_id, original_question, normalized_question,
            category, question_type, options_json, status, provenance_json, context_json, platform, answered_at, confirmed_at, freshness_days, answer_blob, deleted_at, created_at, updated_at)
            VALUES ($id, $s, $d, $p, $q, $n, $c, $qt, $o, $st, $pr, $ctx, $pl, $a, $a, $f, $b, NULL, $t, $t)",
        ("$id", r.Id), ("$s", r.SourceAnswerId), ("$d", Db.DeviceId), ("$p", r.PatternId), ("$q", r.Question), ("$n", r.Normalized), ("$c", r.Category), ("$qt", r.Type),
        ("$o", r.OptionsJson), ("$st", r.Status), ("$pr", r.ProvenanceJson), ("$ctx", r.ContextJson), ("$pl", r.Platform), ("$a", r.AnsweredAt), ("$f", r.FreshnessDays), ("$b", r.Blob), ("$t", now));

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
