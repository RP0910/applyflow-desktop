using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;
using ApplyFlow.Desktop.Sync;

namespace ApplyFlow.Desktop.ApplyMind;

internal static class Transfer
{
    public const int Schema = 1;
    private static readonly string[] Parts = ["records", "history", "facts", "tombstones", "reviews", "settings", "model"];

    public static string PartChecksum(JsonNode? value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canon.Stringify(value)))).ToLowerInvariant();

    public static JsonObject WithChecksums(JsonObject section)
    {
        var checksums = new JsonObject();
        foreach (var part in Parts) checksums[part] = PartChecksum(section[part]);
        section["checksums"] = checksums;
        return section;
    }

    /// <summary>Replaces half characters that .NET cannot read. The section is returned unchanged when there are none.</summary>
    public static JsonObject Repair(JsonNode section)
    {
        var text = Canon.Stringify(section);
        var repaired = JsonUtil.ParseNode(text)!.AsObject();
        return WithChecksums(repaired);
    }

    public static JsonObject DefaultSettings(bool? autoFill) => new()
    {
        ["freshnessDays"] = 90,
        ["coldStart"] = new JsonObject { ["minRecords"] = 80, ["minPatterns"] = 25, ["minHeldOutPatterns"] = 20 },
        ["autoFillSavedAnswers"] = autoFill,
    };

    public static bool SameContext(JsonObject? a, JsonObject? b)
    {
        if (a is null || b is null) return false;
        if (a["scope"]?.ToString() != b["scope"]?.ToString()) return false;
        if (a["scope"]?.ToString() != "job") return true;
        return a["platform"]?.ToString() == b["platform"]?.ToString() && a["jobTitle"]?.ToString() == b["jobTitle"]?.ToString();
    }

    public static string FingerprintOf(JsonArray records)
    {
        var lines = new JsonArray();
        foreach (var r in records.OfType<JsonObject>()
                     .Where(r => r["deletedAt"] is null && r["status"]?.ToString() == "verified")
                     .Select(r => $"{r["id"]}\t{(r["normalizedQuestion"]?.ToString() ?? "").Trim()}\t{PartChecksum(JsonValue.Create(r["answer"]?.ToString() ?? ""))}")
                     .OrderBy(s => s, StringComparer.Ordinal))
            lines.Add(r);
        return PartChecksum(lines);
    }

    public static JsonObject VerifySection(JsonNode? raw)
    {
        if (raw is not JsonObject section) throw new InvalidOperationException("The ApplyMind section is missing or damaged.");
        if (section["schema"] is not JsonValue) throw new InvalidOperationException("The ApplyMind section has no schema version.");
        var schema = section["schema"].AsNumber() ?? 0;
        if (schema > Schema) throw new InvalidOperationException("This ApplyMind section was made by a newer version of ApplyFlow. Update ApplyFlow on this computer and try again.");
        if (schema < 1) throw new InvalidOperationException("The ApplyMind section is not a version this ApplyFlow can read.");
        foreach (var part in Parts)
        {
            var expected = section["checksums"]?[part]?.ToString();
            if (string.IsNullOrEmpty(expected) || PartChecksum(section[part]) != expected)
                throw new InvalidOperationException($"The ApplyMind {part} checksum does not match. Nothing was imported.");
        }
        if (section["records"] is not JsonArray || section["history"] is not JsonArray)
            throw new InvalidOperationException("The ApplyMind section is missing its records.");
        return section;
    }

    public static JsonObject ReadSection(Store store, byte[] key, string appVersion, bool? autoFill)
    {
        var records = new JsonArray();
        foreach (var r in store.Query("SELECT * FROM applymind_records"))
        {
            records.Add(new JsonObject
            {
                ["id"] = r["id"]?.ToString(),
                ["sourceAnswerId"] = r["source_answer_id"]?.ToString(),
                ["deviceId"] = r["device_id"]?.ToString(),
                ["patternId"] = r["pattern_id"]?.ToString(),
                ["originalQuestion"] = r["original_question"]?.ToString(),
                ["normalizedQuestion"] = r["normalized_question"]?.ToString(),
                ["category"] = r["category"]?.ToString(),
                ["questionType"] = r["question_type"]?.ToString(),
                ["options"] = JsonUtil.ParseNode(r["options_json"]?.ToString() ?? "[]"),
                ["answer"] = Crypto.OpenJson<string>(key, r["answer_blob"]!.ToString()!),
                ["status"] = r["status"]?.ToString(),
                ["provenance"] = Service.ProvenanceOf(r["provenance_json"]),
                ["context"] = Service.ContextOf(r["context_json"]),
                ["platform"] = r["platform"]?.ToString(),
                ["answeredAt"] = r["answered_at"]?.ToString(),
                ["confirmedAt"] = r["confirmed_at"]?.ToString(),
                ["freshnessDays"] = r["freshness_days"] is null ? null : Convert.ToInt32(r["freshness_days"]),
                ["deletedAt"] = r["deleted_at"]?.ToString(),
                ["createdAt"] = r["created_at"]?.ToString(),
                ["updatedAt"] = r["updated_at"]?.ToString(),
            });
        }
        var history = new JsonArray();
        foreach (var r in store.Query("SELECT * FROM applymind_history"))
        {
            history.Add(new JsonObject
            {
                ["id"] = r["id"]?.ToString(),
                ["recordId"] = r["record_id"]?.ToString(),
                ["at"] = r["at"]?.ToString(),
                ["deviceId"] = r["device_id"]?.ToString(),
                ["action"] = r["action"]?.ToString(),
                ["status"] = r["status"]?.ToString(),
                ["answer"] = Crypto.OpenJson<string>(key, r["answer_blob"]!.ToString()!),
            });
        }
        var facts = new JsonArray();
        foreach (var r in store.Query("SELECT * FROM applymind_facts"))
        {
            facts.Add(new JsonObject
            {
                ["id"] = r["id"]?.ToString(),
                ["factKey"] = r["fact_key"]?.ToString(),
                ["kind"] = r["kind"]?.ToString(),
                ["label"] = r["label"]?.ToString(),
                ["country"] = r["country"]?.ToString(),
                ["sourceAnswerId"] = r["source_answer_id"]?.ToString(),
                ["freshnessDays"] = r["freshness_days"] is null ? null : Convert.ToInt32(r["freshness_days"]),
                ["confirmedAt"] = r["confirmed_at"]?.ToString(),
                ["deviceId"] = r["device_id"]?.ToString(),
                // A confirmed proposal is stored as {question, value}. Only the value travels.
                ["value"] = Crypto.OpenText(key, r["value_blob"]!.ToString()!),
            });
        }
        var tombstones = new JsonArray();
        foreach (var r in store.Query("SELECT * FROM applymind_tombstones"))
        {
            tombstones.Add(new JsonObject
            {
                ["id"] = r["id"]?.ToString(),
                ["sourceAnswerId"] = r["source_answer_id"]?.ToString(),
                ["patternId"] = r["pattern_id"]?.ToString(),
                ["deletedAt"] = r["deleted_at"]?.ToString(),
                ["deviceId"] = r["device_id"]?.ToString(),
            });
        }
        var reviews = new JsonArray();
        foreach (var r in store.Query("SELECT * FROM applymind_reviews WHERE status = 'open'"))
        {
            reviews.Add(new JsonObject
            {
                ["id"] = r["id"]?.ToString(),
                ["kind"] = r["kind"]?.ToString() == "conflict" ? "conflict" : "review",
                ["status"] = "open",
                ["normalizedQuestion"] = r["normalized_question"]?.ToString(),
                ["question"] = r["question"]?.ToString(),
                ["recordId"] = r["record_id"]?.ToString(),
                ["otherRecordId"] = r["other_record_id"]?.ToString(),
                ["answer"] = Crypto.OpenJson<string>(key, r["answer_blob"]!.ToString()!),
                ["otherAnswer"] = r["other_answer_blob"] is null ? null : Crypto.OpenJson<string>(key, r["other_answer_blob"]!.ToString()!),
                ["context"] = Service.ContextOf(r["context_json"]),
                ["otherContext"] = r["other_context_json"] is null ? null : Service.ContextOf(r["other_context_json"]),
                ["origin"] = r["origin"]?.ToString(),
                ["otherOrigin"] = r["other_origin"]?.ToString(),
                ["createdAt"] = r["created_at"]?.ToString(),
            });
        }
        var modelRow = store.Query("SELECT version, trained_at, records, patterns, held_out_patterns, tier_a_unlocked FROM applymind_models WHERE active = 1 ORDER BY trained_at DESC LIMIT 1").FirstOrDefault();
        JsonObject? model = null;
        if (modelRow != null)
        {
            model = new JsonObject
            {
                ["version"] = modelRow["version"]?.ToString(),
                ["trainedAt"] = modelRow["trained_at"]?.ToString(),
                ["records"] = Convert.ToInt32(modelRow["records"] ?? 0),
                ["patterns"] = Convert.ToInt32(modelRow["patterns"] ?? 0),
                ["heldOutPatterns"] = Convert.ToInt32(modelRow["held_out_patterns"] ?? 0),
                ["tierAUnlocked"] = Convert.ToInt32(modelRow["tier_a_unlocked"] ?? 0) != 0,
                ["fingerprint"] = FingerprintOf(records),
                ["embedding"] = null,
            };
        }
        return WithChecksums(new JsonObject
        {
            ["schema"] = 1,
            ["appVersion"] = appVersion,
            ["deviceId"] = store.DeviceId,
            ["exportedAt"] = JsonUtil.Now(),
            ["records"] = records,
            ["history"] = history,
            ["facts"] = facts,
            ["tombstones"] = tombstones,
            ["reviews"] = reviews,
            ["settings"] = DefaultSettings(autoFill),
            ["model"] = model,
        });
    }

    public static JsonObject MergeKnowledge(JsonObject local, JsonObject incoming)
    {
        var records = new Dictionary<string, JsonObject>();
        foreach (var r in Arr(local["records"])) records[Str(r, "id")] = Clone(r);
        var history = new Dictionary<string, JsonObject>();
        foreach (var h in Arr(local["history"])) history[Str(h, "id")] = Clone(h);
        var tombstones = new Dictionary<string, JsonObject>();
        foreach (var t in Arr(local["tombstones"]).Concat(Arr(incoming["tombstones"])))
        {
            if (!tombstones.TryGetValue(Str(t, "id"), out var prev) || string.CompareOrdinal(Str(t, "deletedAt"), Str(prev, "deletedAt")) > 0)
                tombstones[Str(t, "id")] = Clone(t);
        }
        var reviews = new Dictionary<string, JsonObject>();
        foreach (var item in Arr(local["reviews"]).Concat(Arr(incoming["reviews"])))
            if (Str(item, "status") == "open") reviews[Str(item, "id")] = Clone(item);
        var facts = new Dictionary<string, JsonObject>();
        foreach (var f in Arr(local["facts"])) facts[Str(f, "factKey")] = PlainFact(f);

        var added = 0;
        var merged = 0;
        var skipped = 0;
        var conflicts = 0;
        List<JsonObject> ForRecord(string id) => history.Values.Where(h => Str(h, "recordId") == id).ToList();
        void Adopt(string recordId, List<JsonObject> items)
        {
            foreach (var item in items)
            {
                if (history.ContainsKey(Str(item, "id"))) continue;
                var copy = Clone(item);
                copy["recordId"] = recordId;
                history[Str(item, "id")] = copy;
            }
        }
        void AddConflict(string question, string normalized, JsonObject left, JsonObject right)
        {
            var id = ConflictId(normalized, Str(left, "answer"), Str(right, "answer"));
            if (reviews.ContainsKey(id)) return;
            reviews[id] = new JsonObject
            {
                ["id"] = id,
                ["kind"] = "conflict",
                ["status"] = "open",
                ["normalizedQuestion"] = normalized,
                ["question"] = question,
                ["recordId"] = left["id"]?.DeepClone(),
                ["otherRecordId"] = right["id"]?.DeepClone(),
                ["answer"] = left["answer"]?.DeepClone(),
                ["otherAnswer"] = right["answer"]?.DeepClone(),
                ["context"] = left["context"]?.DeepClone(),
                ["otherContext"] = right["context"]?.DeepClone(),
                ["origin"] = left["deviceId"]?.DeepClone(),
                ["otherOrigin"] = right["deviceId"]?.DeepClone(),
                ["createdAt"] = JsonUtil.Now(),
            };
            conflicts++;
        }
        bool Tombstoned(JsonObject record) => tombstones.Values.Any(t =>
            (t["sourceAnswerId"] != null && t["sourceAnswerId"]!.ToString() == record["sourceAnswerId"]?.ToString())
            || Str(t, "id") == Str(record, "id")
            || Str(t, "id") == $"tomb_{record["sourceAnswerId"]}");

        foreach (var inc in Arr(incoming["records"]))
        {
            var incomingHist = Arr(incoming["history"]).Where(h => Str(h, "recordId") == Str(inc, "id")).ToList();
            if (records.TryGetValue(Str(inc, "id"), out var sameId))
            {
                var localHist = ForRecord(Str(inc, "id"));
                if (SameHistory(localHist, incomingHist) && Str(sameId, "answer") == Str(inc, "answer") && Str(sameId, "status") == Str(inc, "status") && Str(sameId, "deletedAt") == Str(inc, "deletedAt"))
                {
                    skipped++;
                    continue;
                }
                if (Continues(localHist, incomingHist))
                {
                    var keptId = Str(sameId, "id");
                    var copy = Clone(inc);
                    copy["id"] = keptId;
                    records[keptId] = copy;
                    Adopt(keptId, incomingHist);
                    merged++;
                    continue;
                }
                if (Continues(incomingHist, localHist) || Str(sameId, "answer").Trim() == Str(inc, "answer").Trim())
                {
                    Adopt(Str(sameId, "id"), incomingHist);
                    merged++;
                    continue;
                }
                if (Str(sameId, "status") == "verified" && Str(inc, "status") != "verified")
                {
                    Adopt(Str(sameId, "id"), incomingHist);
                    skipped++;
                    continue;
                }
                if (Str(inc, "status") == "verified" && Str(sameId, "status") != "verified")
                {
                    var keptId = Str(sameId, "id");
                    var copy = Clone(inc);
                    copy["id"] = keptId;
                    records[keptId] = copy;
                    Adopt(keptId, incomingHist);
                    merged++;
                    continue;
                }
                if (SameContext(sameId["context"] as JsonObject, inc["context"] as JsonObject))
                    AddConflict(Str(sameId, "originalQuestion"), Str(sameId, "normalizedQuestion"), sameId, inc);
                Adopt(Str(sameId, "id"), incomingHist);
                continue;
            }

            var live = records.Values.Where(r => r["deletedAt"] is null).ToList();
            var bySource = !string.IsNullOrEmpty(Str(inc, "sourceAnswerId")) ? live.FirstOrDefault(r => Str(r, "sourceAnswerId") == Str(inc, "sourceAnswerId")) : null;
            if (bySource != null)
            {
                if (Str(bySource, "answer").Trim() == Str(inc, "answer").Trim())
                {
                    Adopt(Str(bySource, "id"), incomingHist);
                    merged++;
                    continue;
                }
                if (Str(bySource, "status") == "verified" || Str(inc, "status") == "verified")
                {
                    AddConflict(Str(bySource, "originalQuestion"), Str(bySource, "normalizedQuestion"), bySource, inc);
                    if (Str(inc, "status") == "verified" && Str(bySource, "status") != "verified")
                    {
                        var keptId = Str(bySource, "id");
                        var copy = Clone(inc);
                        copy["id"] = keptId;
                        copy["sourceAnswerId"] = bySource["sourceAnswerId"]?.DeepClone();
                        records[keptId] = copy;
                    }
                    continue;
                }
            }

            var samePattern = live.Where(r => Str(r, "normalizedQuestion").Trim() == Str(inc, "normalizedQuestion").Trim() && SameContext(r["context"] as JsonObject, inc["context"] as JsonObject)).ToList();
            var sameAnswer = samePattern.FirstOrDefault(r => Str(r, "answer").Trim() == Str(inc, "answer").Trim());
            if (sameAnswer != null)
            {
                Adopt(Str(sameAnswer, "id"), incomingHist);
                merged++;
                continue;
            }
            var clash = samePattern.FirstOrDefault(r => Str(r, "status") == "verified" && Str(inc, "status") == "verified");
            records[Str(inc, "id")] = Clone(inc);
            Adopt(Str(inc, "id"), incomingHist);
            added++;
            if (clash != null) AddConflict(Str(clash, "originalQuestion"), Str(clash, "normalizedQuestion"), clash, inc);
        }

        foreach (var record in records.Values)
            if (Tombstoned(record) && record["deletedAt"] is null) record["deletedAt"] = JsonUtil.Now();

        foreach (var fact in Arr(incoming["facts"]).Select(PlainFact))
        {
            if (!facts.TryGetValue(Str(fact, "factKey"), out var prev))
            {
                facts[Str(fact, "factKey")] = fact;
                added++;
                continue;
            }
            if (Str(prev, "value") == Str(fact, "value"))
            {
                skipped++;
                continue;
            }
            var id = ConflictId(Str(fact, "factKey"), Str(prev, "value"), Str(fact, "value"));
            if (!reviews.ContainsKey(id))
            {
                reviews[id] = new JsonObject
                {
                    ["id"] = id,
                    ["kind"] = "conflict",
                    ["status"] = "open",
                    ["normalizedQuestion"] = fact["factKey"]?.DeepClone(),
                    ["question"] = fact["label"]?.DeepClone(),
                    ["recordId"] = prev["id"]?.DeepClone(),
                    ["otherRecordId"] = fact["id"]?.DeepClone(),
                    ["answer"] = prev["value"]?.DeepClone(),
                    ["otherAnswer"] = fact["value"]?.DeepClone(),
                    ["context"] = GeneralContext(),
                    ["otherContext"] = null,
                    ["origin"] = prev["deviceId"]?.DeepClone(),
                    ["otherOrigin"] = fact["deviceId"]?.DeepClone(),
                    ["createdAt"] = JsonUtil.Now(),
                };
                conflicts++;
            }
        }

        return new JsonObject
        {
            ["records"] = ToArr(records.Values),
            ["history"] = ToArr(history.Values),
            ["facts"] = ToArr(facts.Values),
            ["tombstones"] = ToArr(tombstones.Values),
            ["reviews"] = ToArr(reviews.Values),
            ["added"] = added,
            ["merged"] = merged,
            ["skipped"] = skipped,
            ["conflicts"] = conflicts,
        };
    }

    public static void WriteMerged(Store store, JsonObject merged, byte[] key)
    {
        foreach (var record in Arr(merged["records"])) UpsertRecord(store, record, key);
        foreach (var item in Arr(merged["history"]))
        {
            if (store.Scalar("SELECT id FROM applymind_history WHERE id = $id", ("$id", Str(item, "id"))) != null) continue;
            store.Exec("INSERT INTO applymind_history(id, record_id, at, device_id, action, status, answer_blob) VALUES ($id, $r, $t, $d, $a, $s, $b)",
                ("$id", Str(item, "id")), ("$r", Str(item, "recordId")), ("$t", Str(item, "at")), ("$d", Str(item, "deviceId")),
                ("$a", Str(item, "action")), ("$s", Str(item, "status")), ("$b", Crypto.SealJson(key, Str(item, "answer"))));
        }
        foreach (var fact in Arr(merged["facts"]))
        {
            store.Exec(@"INSERT INTO applymind_facts(id, fact_key, kind, label, country, source_answer_id, freshness_days, confirmed_at, device_id, value_blob)
                VALUES ($id, $k, $kind, $l, $c, $s, $f, $now, $d, $v)
                ON CONFLICT(fact_key) DO NOTHING",
                ("$id", Str(fact, "id")), ("$k", Str(fact, "factKey")), ("$kind", Str(fact, "kind")), ("$l", Str(fact, "label")),
                ("$c", fact["country"]?.ToString()), ("$s", fact["sourceAnswerId"]?.ToString()),
                ("$f", fact["freshnessDays"] is null ? DBNull.Value : Convert.ToInt32(fact["freshnessDays"]!.ToString())),
                ("$now", Str(fact, "confirmedAt")), ("$d", Str(fact, "deviceId")), ("$v", Crypto.SealJson(key, Str(fact, "value"))));
        }
        foreach (var item in Arr(merged["tombstones"]))
            store.Exec(@"INSERT INTO applymind_tombstones(id, source_answer_id, pattern_id, deleted_at, device_id) VALUES ($id, $s, $p, $t, $d)
                ON CONFLICT(id) DO UPDATE SET deleted_at = excluded.deleted_at",
                ("$id", Str(item, "id")), ("$s", item["sourceAnswerId"]?.ToString()), ("$p", item["patternId"]?.ToString()),
                ("$t", Str(item, "deletedAt")), ("$d", Str(item, "deviceId")));
        foreach (var review in Arr(merged["reviews"]))
        {
            if (Str(review, "status") != "open") continue;
            if (store.Scalar("SELECT id FROM applymind_reviews WHERE id = $id", ("$id", Str(review, "id"))) != null) continue;
            store.Exec(@"INSERT INTO applymind_reviews(id, kind, status, normalized_question, question, record_id, other_record_id, answer_blob, other_answer_blob, context_json, other_context_json, origin, other_origin, created_at, resolved_at)
                VALUES ($id, $k, 'open', $n, $q, $r, $o, $a, $oa, $c, $oc, $or, $oo, $t, NULL)",
                ("$id", Str(review, "id")), ("$k", Str(review, "kind")), ("$n", Str(review, "normalizedQuestion")),
                ("$q", Str(review, "question")), ("$r", review["recordId"]?.ToString()), ("$o", review["otherRecordId"]?.ToString()),
                ("$a", Crypto.SealJson(key, Str(review, "answer"))),
                ("$oa", review["otherAnswer"] is null ? null : Crypto.SealJson(key, review["otherAnswer"]!.ToString())),
                ("$c", (review["context"] ?? GeneralContext()).ToJson()),
                ("$oc", review["otherContext"]?.ToJson()), ("$or", Str(review, "origin")),
                ("$oo", review["otherOrigin"]?.ToString()), ("$t", Str(review, "createdAt")));
        }
    }

    private static void UpsertRecord(Store store, JsonObject record, byte[] key)
    {
        store.Exec(@"INSERT INTO applymind_patterns(id, category, normalized, created_at, device_id) VALUES ($id, $c, $n, $t, $d)
            ON CONFLICT(id) DO UPDATE SET normalized = excluded.normalized",
            ("$id", Str(record, "patternId")), ("$c", Str(record, "category")), ("$n", Str(record, "normalizedQuestion")),
            ("$t", Str(record, "createdAt")), ("$d", Str(record, "deviceId")));
        store.Exec(@"INSERT INTO applymind_records(id, source_answer_id, device_id, pattern_id, original_question, normalized_question,
              category, question_type, options_json, status, provenance_json, context_json, platform, answered_at, confirmed_at,
              freshness_days, answer_blob, deleted_at, created_at, updated_at)
            VALUES ($id, $src, $d, $p, $q, $n, $c, $qt, $o, $st, $pr, $ctx, $plat, $a, $cf, $f, $blob, $del, $cr, $u)
            ON CONFLICT(id) DO UPDATE SET source_answer_id = excluded.source_answer_id, pattern_id = excluded.pattern_id,
              original_question = excluded.original_question, normalized_question = excluded.normalized_question, category = excluded.category,
              question_type = excluded.question_type, options_json = excluded.options_json, status = excluded.status,
              provenance_json = excluded.provenance_json, context_json = excluded.context_json, platform = excluded.platform,
              freshness_days = excluded.freshness_days, answer_blob = excluded.answer_blob, deleted_at = excluded.deleted_at, updated_at = excluded.updated_at",
            ("$id", Str(record, "id")), ("$src", record["sourceAnswerId"]?.ToString()), ("$d", Str(record, "deviceId")),
            ("$p", Str(record, "patternId")), ("$q", Str(record, "originalQuestion")), ("$n", Str(record, "normalizedQuestion")),
            ("$c", Str(record, "category")), ("$qt", Str(record, "questionType")),
            ("$o", (record["options"] ?? new JsonArray()).ToJson()), ("$st", Str(record, "status")),
            ("$pr", (record["provenance"] ?? new JsonObject()).ToJson()),
            ("$ctx", (record["context"] ?? GeneralContext()).ToJson()),
            ("$plat", record["platform"]?.ToString()), ("$a", Str(record, "answeredAt")), ("$cf", Str(record, "confirmedAt")),
            ("$f", record["freshnessDays"] is null ? DBNull.Value : Convert.ToInt32(record["freshnessDays"]!.ToString())),
            ("$blob", Crypto.SealJson(key, Str(record, "answer"))), ("$del", record["deletedAt"]?.ToString()),
            ("$cr", Str(record, "createdAt")), ("$u", Str(record, "updatedAt")));
    }

    private static JsonObject GeneralContext() => Service.ContextOf(null);

    /// <summary>Files exported by the Electron app can hold a confirmed fact as {question, value} instead of its text.</summary>
    private static JsonObject PlainFact(JsonObject fact)
    {
        var copy = Clone(fact);
        if (copy["value"] is JsonObject wrapped) copy["value"] = wrapped["value"].AsString() ?? "";
        return copy;
    }

    private static bool SameHistory(List<JsonObject> a, List<JsonObject> b)
    {
        var as_ = HistorySignature(a);
        var bs = HistorySignature(b);
        return as_.Count == bs.Count && as_.Zip(bs).All(p => p.First == p.Second);
    }

    private static List<string> HistorySignature(List<JsonObject> items) =>
        items.Select(h => $"{Str(h, "id")}|{Str(h, "at")}|{Str(h, "action")}|{Str(h, "status")}|{Str(h, "answer")}").OrderBy(s => s, StringComparer.Ordinal).ToList();

    private static bool Continues(List<JsonObject> shorter, List<JsonObject> longer)
    {
        if (longer.Count <= shorter.Count) return false;
        var ids = longer.Select(h => Str(h, "id")).ToHashSet();
        return shorter.All(h => ids.Contains(Str(h, "id")));
    }

    private static string ConflictId(string normalized, string left, string right)
    {
        var answers = string.Join("|", new[] { left.Trim(), right.Trim() }.OrderBy(s => s, StringComparer.Ordinal));
        return "cf_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{normalized.Trim()}|{answers}"))).ToLowerInvariant()[..24];
    }

    private static List<JsonObject> Arr(JsonNode? n) => (n as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
    private static JsonArray ToArr(IEnumerable<JsonObject> items)
    {
        var a = new JsonArray();
        foreach (var i in items) a.Add(i);
        return a;
    }
    private static JsonObject Clone(JsonObject o) => o.DeepClone()!.AsObject();
    private static string Str(JsonObject o, string k) => o[k]?.ToString() ?? "";
}
