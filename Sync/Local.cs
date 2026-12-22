using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Sync;

internal static class Local
{
    public const string PostingMarkerPrefix = "contacts.fromPosting.";
    public static readonly string[] DeviceSettings = ["saveLocation", "availableModels", "modelsRefreshedAt"];

    public static (JsonObject Snapshot, Dictionary<string, byte[]> Blobs) ReadLocal(Store store)
    {
        var blobs = new Dictionary<string, byte[]>();
        return store.InTransaction(() =>
        {
            var applications = new JsonArray();
            foreach (var r in store.Query("SELECT data, sync_clock, synced_at FROM applications"))
            {
                var record = Store.NormalizeApplication(JsonUtil.ParseNode(r["data"]?.ToString() ?? "{}") as JsonObject ?? new JsonObject());
                applications.Add(new JsonObject
                {
                    ["record"] = record,
                    ["clock"] = Clock.Parse(r["sync_clock"]?.ToString()),
                    ["syncedAt"] = r["synced_at"]?.ToString(),
                });
            }
            var contacts = new JsonArray();
            foreach (var r in store.Query("SELECT * FROM contacts"))
            {
                contacts.Add(new JsonObject
                {
                    ["id"] = r["id"]?.ToString(),
                    ["applicationId"] = r["application_id"]?.ToString(),
                    ["name"] = r["name"]?.ToString() ?? "",
                    ["role"] = r["role"]?.ToString() ?? "",
                    ["phone"] = r["phone"]?.ToString() ?? "",
                    ["email"] = r["email"]?.ToString() ?? "",
                    ["source"] = r["source"]?.ToString() == "job posting" ? "job posting" : "you",
                    ["createdAt"] = r["created_at"]?.ToString() ?? "",
                    ["updatedAt"] = string.IsNullOrEmpty(r["updated_at"]?.ToString()) ? r["created_at"]?.ToString() ?? "" : r["updated_at"]!.ToString(),
                });
            }
            var documents = new JsonArray();
            foreach (var r in store.Query("SELECT * FROM documents"))
            {
                documents.Add(new JsonObject
                {
                    ["id"] = r["id"]?.ToString(),
                    ["applicationId"] = r["application_id"]?.ToString(),
                    ["jobKey"] = r["job_key"]?.ToString(),
                    ["kind"] = r["kind"]?.ToString(),
                    ["version"] = Convert.ToInt32(r["version"] ?? 0),
                    ["format"] = r["format"]?.ToString(),
                    ["filePath"] = r["file_path"]?.ToString(),
                    ["json"] = r["json"]?.ToString() ?? "",
                    ["engine"] = r["engine"]?.ToString(),
                    ["model"] = r["model"]?.ToString(),
                    ["sentAt"] = r["sent_at"]?.ToString(),
                    ["createdAt"] = r["created_at"]?.ToString(),
                    ["updatedAt"] = r["updated_at"]?.ToString(),
                });
            }
            var sessions = new JsonArray();
            foreach (var r in store.Query("SELECT data FROM sessions")) sessions.Add(JsonUtil.ParseNode(r["data"]?.ToString() ?? "{}"));
            var research = new JsonArray();
            foreach (var r in store.Query("SELECT job_key, data, updated_at FROM company_research"))
                research.Add(new JsonObject { ["jobKey"] = r["job_key"]?.ToString(), ["data"] = JsonUtil.ParseNode(r["data"]?.ToString() ?? "null"), ["updatedAt"] = r["updated_at"]?.ToString() });
            var resumes = new JsonArray();
            foreach (var r in store.Query("SELECT data, source_data, is_default FROM resumes"))
            {
                var resume = JsonUtil.ParseNode(r["data"]?.ToString() ?? "{}")!.AsObject();
                resume["isDefault"] = Convert.ToInt32(r["is_default"] ?? 0) == 1;
                resume.Remove("sourceData");
                string? sha = null;
                if (r["source_data"] is byte[] blob && blob.Length > 0)
                {
                    sha = Archive.Sha256(blob);
                    blobs[sha] = blob;
                }
                resumes.Add(new JsonObject { ["resume"] = resume, ["sourceSha256"] = sha });
            }
            var kv = new JsonObject();
            foreach (var r in store.Query("SELECT key, value FROM kv"))
            {
                var key = r["key"]?.ToString() ?? "";
                if (key == Paths.SettingsKey || key == Paths.RemindersKey || key.StartsWith(PostingMarkerPrefix, StringComparison.Ordinal))
                {
                    try { kv[key] = JsonUtil.ParseNode(r["value"]?.ToString() ?? "null"); } catch { /* skip */ }
                }
            }
            var tombstones = new JsonArray();
            foreach (var r in store.Query("SELECT * FROM sync_tombstones"))
                tombstones.Add(new JsonObject { ["entity"] = r["entity"]?.ToString(), ["id"] = r["id"]?.ToString(), ["matchKey"] = r["match_key"]?.ToString(), ["deletedAt"] = r["deleted_at"]?.ToString() });
            var aliases = new JsonArray();
            foreach (var r in store.Query("SELECT * FROM sync_aliases"))
                aliases.Add(new JsonObject { ["entity"] = r["entity"]?.ToString(), ["from"] = r["from_id"]?.ToString(), ["to"] = r["to_id"]?.ToString() });

            var snapshot = new JsonObject
            {
                ["deviceId"] = store.DeviceId,
                ["applications"] = applications,
                ["contacts"] = contacts,
                ["documents"] = documents,
                ["sessions"] = sessions,
                ["companyResearch"] = research,
                ["resumes"] = resumes,
                ["profile"] = store.GetProfileObject(),
                ["usage"] = Usage(store),
                ["kv"] = kv,
                ["tombstones"] = tombstones,
                ["aliases"] = aliases,
            };
            return (snapshot, blobs);
        });
    }

    public static JsonObject ExportableKv(JsonObject kv)
    {
        var outKv = kv.DeepClone()!.AsObject();
        if (outKv[Paths.SettingsKey] is JsonObject settings)
        {
            foreach (var k in DeviceSettings) settings.Remove(k);
        }
        return outKv;
    }

    public static JsonObject SanitizeSnapshot(JsonNode? raw, List<string> warnings)
    {
        if (raw is not JsonObject src) throw new InvalidOperationException("The file’s data is not in the expected format.");
        var dropped = 0;
        List<JsonObject> Keep(JsonNode? list, Func<JsonObject, bool> ok, Func<JsonObject, JsonObject> map)
        {
            var outList = new List<JsonObject>();
            foreach (var x in list as JsonArray ?? [])
            {
                if (x is JsonObject o && ok(o))
                {
                    try { outList.Add(map(o)); continue; }
                    catch { /* drop */ }
                }
                dropped++;
            }
            return outList;
        }
        bool IsId(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length is > 0 and <= 512;
        bool IsIso(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length <= 40;

        var applications = Keep(src["applications"],
            x => x["record"] is JsonObject rec && IsId(rec["id"]) && IsIso(rec["updatedAt"]),
            x =>
            {
                var r = (x["record"] as JsonObject)!.DeepClone()!.AsObject();
                r["files"] = new JsonArray((r["files"] as JsonArray ?? []).OfType<JsonObject>().Where(f => f["relativePath"].AsString() != null).Select(f => f.DeepClone()).ToArray());
                r["notes"] = new JsonArray((r["notes"] as JsonArray ?? []).OfType<JsonObject>().Where(n => IsId(n["id"]) && n["text"].AsString() != null).Select(n => n.DeepClone()).ToArray());
                r["stageHistory"] = new JsonArray((r["stageHistory"] as JsonArray ?? []).OfType<JsonObject>().Where(h => h["stage"].AsString() != null && h["at"].AsString() != null).Select(h => h.DeepClone()).ToArray());
                return new JsonObject { ["record"] = r, ["clock"] = Clock.Parse(x["clock"]), ["syncedAt"] = null };
            });
        var contacts = Keep(src["contacts"], x => IsId(x["id"]) && IsId(x["applicationId"]), x => new JsonObject
        {
            ["id"] = x["id"]!.ToString(),
            ["applicationId"] = x["applicationId"]!.ToString(),
            ["name"] = Clip(x["name"], 500),
            ["role"] = Clip(x["role"], 500),
            ["phone"] = Clip(x["phone"], 60),
            ["email"] = Clip(x["email"], 320),
            ["source"] = x["source"]?.ToString() == "job posting" ? "job posting" : "you",
            ["createdAt"] = x["createdAt"]?.ToString() ?? "",
            ["updatedAt"] = string.IsNullOrEmpty(x["updatedAt"]?.ToString()) ? x["createdAt"]?.ToString() ?? "" : x["updatedAt"]!.ToString(),
        });
        var documents = Keep(src["documents"],
            x => IsId(x["id"]) && IsId(x["jobKey"]) && (x["kind"]?.ToString() is "resume" or "cover_letter") && int.TryParse(x["version"]?.ToString(), out _) && x["json"].AsString() != null,
            x => new JsonObject
            {
                ["id"] = x["id"]!.ToString(),
                ["applicationId"] = IsId(x["applicationId"]) ? x["applicationId"]!.ToString() : null,
                ["jobKey"] = x["jobKey"]!.ToString(),
                ["kind"] = x["kind"]!.ToString(),
                ["version"] = Convert.ToInt32(x["version"]!.ToString()),
                ["format"] = x["format"]?.ToString(),
                ["filePath"] = null,
                ["json"] = x["json"]!.ToString(),
                ["engine"] = x["engine"]?.ToString(),
                ["model"] = x["model"]?.ToString(),
                ["sentAt"] = x["sentAt"]?.ToString(),
                ["createdAt"] = x["createdAt"]?.ToString() ?? "",
                ["updatedAt"] = x["updatedAt"]?.ToString() ?? "",
                ["fileSha256"] = x["fileSha256"]?.ToString() is string sha && System.Text.RegularExpressions.Regex.IsMatch(sha, "^[0-9a-f]{64}$") ? sha : null,
                ["fileRelativePath"] = x["fileRelativePath"].AsString(),
            });
        var sessions = Keep(src["sessions"], x => IsId(x["jobKey"]) && IsIso(x["updatedAt"]) && x["job"] is JsonObject, x => x.DeepClone()!.AsObject());
        var research = Keep(src["companyResearch"], x => IsId(x["jobKey"]) && x.ContainsKey("data"),
            x => new JsonObject { ["jobKey"] = x["jobKey"]!.ToString(), ["data"] = x["data"]?.DeepClone(), ["updatedAt"] = x["updatedAt"]?.ToString() ?? "" });
        var resumes = Keep(src["resumes"], x => x["resume"] is JsonObject r && IsId(r["id"]) && IsIso(r["updatedAt"]),
            x => new JsonObject
            {
                ["resume"] = x["resume"]!.DeepClone(),
                ["sourceSha256"] = x["sourceSha256"]?.ToString() is string sha && System.Text.RegularExpressions.Regex.IsMatch(sha, "^[0-9a-f]{64}$") ? sha : null,
            });
        var usage = Keep(src["usage"], x => IsId(x["gid"]), x => new JsonObject
        {
            ["gid"] = x["gid"]!.ToString(),
            ["jobKey"] = x["jobKey"]?.ToString(),
            ["applicationId"] = x["applicationId"]?.ToString(),
            ["task"] = x["task"]?.ToString() ?? "",
            ["model"] = x["model"]?.ToString() ?? "",
            ["inputTokens"] = Num(x["inputTokens"]),
            ["cacheRead"] = Num(x["cacheRead"]),
            ["cacheWrite"] = Num(x["cacheWrite"]),
            ["outputTokens"] = Num(x["outputTokens"]),
            ["at"] = x["at"]?.ToString() ?? "",
        });
        var tombstones = Keep(src["tombstones"],
            x => x["entity"]?.ToString() is "application" or "contact" or "resume" or "session" && IsId(x["id"]) && IsIso(x["deletedAt"]),
            x => new JsonObject { ["entity"] = x["entity"]!.ToString(), ["id"] = x["id"]!.ToString(), ["matchKey"] = IsId(x["matchKey"]) ? x["matchKey"]!.ToString() : null, ["deletedAt"] = x["deletedAt"]!.ToString() });
        var aliases = Keep(src["aliases"],
            x => x["entity"]?.ToString() is "application" or "resume" && IsId(x["from"]) && IsId(x["to"]),
            x => new JsonObject { ["entity"] = x["entity"]!.ToString(), ["from"] = x["from"]!.ToString(), ["to"] = x["to"]!.ToString() });
        var kv = new JsonObject();
        if (src["kv"] is JsonObject rawKv)
        {
            foreach (var (k, v) in rawKv)
            {
                if (k == Paths.SettingsKey || k == Paths.RemindersKey || (k.StartsWith(PostingMarkerPrefix, StringComparison.Ordinal) && k.Length < 600))
                    kv[k] = v?.DeepClone();
            }
        }
        JsonObject? profile = src["profile"] as JsonObject;
        if (profile != null)
        {
            profile = profile.DeepClone()!.AsObject();
            if (profile["approvedAnswers"] is not JsonArray) profile["approvedAnswers"] = new JsonArray();
        }
        if (dropped > 0) warnings.Add($"{dropped} damaged record{(dropped == 1 ? " was" : "s were")} ignored.");
        return new JsonObject
        {
            ["deviceId"] = src["deviceId"]?.ToString() ?? "",
            ["applications"] = ToArr(applications),
            ["contacts"] = ToArr(contacts),
            ["documents"] = ToArr(documents),
            ["sessions"] = ToArr(sessions),
            ["companyResearch"] = ToArr(research),
            ["resumes"] = ToArr(resumes),
            ["profile"] = profile,
            ["usage"] = ToArr(usage),
            ["kv"] = kv,
            ["tombstones"] = ToArr(tombstones),
            ["aliases"] = ToArr(aliases),
        };
    }

    public static void ApplyPlan(Store store, MergePlan plan, Dictionary<string, byte[]> blobs, string now, Action? beforeCommit = null)
    {
        store.InTransaction(() =>
        {
            foreach (var (from, to) in plan.AppsRenames)
            {
                store.Exec("UPDATE contacts SET application_id = $to WHERE application_id = $from", ("$to", to), ("$from", from));
                store.Exec("UPDATE documents SET application_id = $to WHERE application_id = $from", ("$to", to), ("$from", from));
                store.Exec("UPDATE usage SET application_id = $to WHERE application_id = $from", ("$to", to), ("$from", from));
                foreach (var r in store.Query("SELECT job_key, data FROM sessions WHERE data LIKE $p", ("$p", $"%\"applicationId\":{JsonUtil.Stringify(from)}%")))
                {
                    var s = JsonUtil.ParseNode(r["data"]?.ToString() ?? "{}") as JsonObject;
                    if (s is null || s["applicationId"]?.ToString() != from) continue;
                    s["applicationId"] = to;
                    store.Exec("UPDATE sessions SET data = $d WHERE job_key = $k", ("$d", s.ToJson()), ("$k", r["job_key"]?.ToString()));
                }
                store.Exec("DELETE FROM applications WHERE id = $id", ("$id", from));
                store.Exec("DELETE FROM search WHERE application_id = $id", ("$id", from));
                var rem = store.KvGetNode(Paths.RemindersKey) as JsonObject;
                if (rem != null && rem[from] != null)
                {
                    if (rem[to] is null) rem[to] = rem[from]!.DeepClone();
                    rem.Remove(from);
                    store.KvSet(Paths.RemindersKey, rem);
                }
                if (store.KvGet(PostingMarkerPrefix + from) != null)
                {
                    store.KvSet(PostingMarkerPrefix + to, true);
                    store.KvRemove(PostingMarkerPrefix + from);
                }
            }

            foreach (var id in plan.AppsRemove)
            {
                store.Exec("DELETE FROM applications WHERE id = $id", ("$id", id));
                store.Exec("DELETE FROM contacts WHERE application_id = $id", ("$id", id));
                store.Exec("DELETE FROM search WHERE application_id = $id", ("$id", id));
                store.Exec("UPDATE documents SET application_id = NULL WHERE application_id = $id", ("$id", id));
                var rem = store.KvGetNode(Paths.RemindersKey) as JsonObject;
                if (rem != null && rem[id] != null)
                {
                    rem.Remove(id);
                    store.KvSet(Paths.RemindersKey, rem);
                }
            }

            foreach (var e in plan.AppsPut)
            {
                var r = Store.NormalizeApplication((e["record"] as JsonObject)!.DeepClone()!.AsObject());
                store.Exec(@"INSERT INTO applications(id, job_key, company, title, location, stage, job_url, date_prepared, date_applied, follow_up_date, data, updated_at, sync_clock, synced_at)
                    VALUES ($id, $jk, $c, $t, $l, $s, $u, $dp, $da, $fu, $data, $up, $clock, $sy)
                    ON CONFLICT(id) DO UPDATE SET job_key = excluded.job_key, company = excluded.company, title = excluded.title, location = excluded.location,
                      stage = excluded.stage, job_url = excluded.job_url, date_prepared = excluded.date_prepared, date_applied = excluded.date_applied,
                      follow_up_date = excluded.follow_up_date, data = excluded.data, updated_at = excluded.updated_at, sync_clock = excluded.sync_clock,
                      synced_at = excluded.synced_at",
                    ("$id", r["id"]?.ToString()), ("$jk", r["jobKey"]?.ToString()), ("$c", r["company"]?.ToString()), ("$t", r["title"]?.ToString()),
                    ("$l", r["location"]?.ToString()), ("$s", r["stage"]?.ToString()), ("$u", r["jobUrl"]?.ToString()),
                    ("$dp", r["datePrepared"]?.ToString()), ("$da", NullIfEmpty(r["dateApplied"]?.ToString())),
                    ("$fu", NullIfEmpty(r["followUpDate"]?.ToString())), ("$data", r.ToJson()),
                    ("$up", r["updatedAt"]?.ToString()), ("$clock", (e["clock"] ?? Clock.Empty()).ToJson()),
                    ("$sy", e["syncedAt"]?.ToString() ?? now));
            }
            foreach (var id in plan.AppsTouched)
                store.Exec("UPDATE applications SET synced_at = $t WHERE id = $id", ("$t", now), ("$id", id));

            foreach (var id in plan.ContactsRemove) store.Exec("DELETE FROM contacts WHERE id = $id", ("$id", id));
            foreach (var c in plan.ContactsPut)
            {
                var phone = string.IsNullOrEmpty(c["phone"]?.ToString()) ? "" : Contacts.FormatPhone(c["phone"]!.ToString()!);
                store.Exec(@"INSERT INTO contacts(id, application_id, name, role, phone, phone_digits, email, source, created_at, updated_at)
                    VALUES ($id, $app, $n, $r, $p, $d, $e, $s, $c, $u)
                    ON CONFLICT(id) DO UPDATE SET application_id = excluded.application_id, name = excluded.name, role = excluded.role, phone = excluded.phone,
                      phone_digits = excluded.phone_digits, email = excluded.email, source = excluded.source, created_at = excluded.created_at, updated_at = excluded.updated_at",
                    ("$id", c["id"]?.ToString()), ("$app", c["applicationId"]?.ToString()), ("$n", c["name"]?.ToString() ?? ""),
                    ("$r", c["role"]?.ToString() ?? ""), ("$p", phone), ("$d", string.IsNullOrEmpty(phone) ? "" : Contacts.PhoneDigits(phone)),
                    ("$e", c["email"]?.ToString() ?? ""), ("$s", c["source"]?.ToString() == "job posting" ? "job posting" : "you"),
                    ("$c", c["createdAt"]?.ToString() ?? now), ("$u", c["updatedAt"]?.ToString() ?? now));
            }

            foreach (var d in plan.DocumentsPut)
            {
                store.Exec(@"INSERT INTO documents(id, application_id, job_key, kind, version, format, file_path, json, engine, model, sent_at, created_at, updated_at)
                    VALUES ($id, $app, $jk, $k, $v, $f, $p, $j, $e, $m, $s, $c, $u)
                    ON CONFLICT(id) DO UPDATE SET application_id = excluded.application_id, format = excluded.format, file_path = excluded.file_path,
                      json = excluded.json, engine = excluded.engine, model = excluded.model, sent_at = excluded.sent_at, created_at = excluded.created_at,
                      updated_at = excluded.updated_at",
                    ("$id", d["id"]?.ToString()), ("$app", d["applicationId"]?.ToString()), ("$jk", d["jobKey"]?.ToString()),
                    ("$k", d["kind"]?.ToString()), ("$v", Convert.ToInt32(d["version"]?.ToString() ?? "0")),
                    ("$f", d["format"]?.ToString()), ("$p", d["filePath"]?.ToString()), ("$j", d["json"]?.ToString() ?? ""),
                    ("$e", d["engine"]?.ToString()), ("$m", d["model"]?.ToString()), ("$s", d["sentAt"]?.ToString()),
                    ("$c", string.IsNullOrEmpty(d["createdAt"]?.ToString()) ? now : d["createdAt"]!.ToString()),
                    ("$u", string.IsNullOrEmpty(d["updatedAt"]?.ToString()) ? now : d["updatedAt"]!.ToString()));
            }

            foreach (var k in plan.SessionsRemove)
            {
                store.Exec("DELETE FROM sessions WHERE job_key = $k", ("$k", k));
                store.Exec("DELETE FROM company_research WHERE job_key = $k", ("$k", k));
            }
            foreach (var s in plan.SessionsPut)
                store.Exec("INSERT INTO sessions(job_key, data, updated_at) VALUES ($k, $d, $u) ON CONFLICT(job_key) DO UPDATE SET data = excluded.data, updated_at = excluded.updated_at",
                    ("$k", s["jobKey"]?.ToString()), ("$d", s.ToJson()), ("$u", s["updatedAt"]?.ToString()));
            foreach (var r in plan.ResearchPut)
                store.Exec("INSERT INTO company_research(job_key, data, updated_at) VALUES ($k, $d, $u) ON CONFLICT(job_key) DO UPDATE SET data = excluded.data, updated_at = excluded.updated_at",
                    ("$k", r["jobKey"]?.ToString()), ("$d", r["data"].ToJson()), ("$u", string.IsNullOrEmpty(r["updatedAt"]?.ToString()) ? now : r["updatedAt"]!.ToString()));

            foreach (var id in plan.ResumesRemove) store.Exec("DELETE FROM resumes WHERE id = $id", ("$id", id));
            foreach (var row in plan.ResumesPut)
            {
                var resume = row["resume"]!.AsObject();
                var sha = row["sourceSha256"]?.ToString();
                byte[]? blob = !string.IsNullOrEmpty(sha) && blobs.TryGetValue(sha, out var b) ? b : null;
                var data = resume.DeepClone()!.AsObject();
                data["sourceData"] = null;
                store.Exec(@"INSERT INTO resumes(id, name, is_default, data, source_data, created_at, updated_at) VALUES ($id, $n, $d, $data, $src, $c, $u)
                    ON CONFLICT(id) DO UPDATE SET name = excluded.name, data = excluded.data,
                      source_data = COALESCE(excluded.source_data, resumes.source_data), updated_at = excluded.updated_at",
                    ("$id", resume["id"]?.ToString()), ("$n", resume["name"]?.ToString() ?? ""),
                    ("$d", resume["isDefault"].AsBool() == true ? 1 : 0), ("$data", data.ToJson()),
                    ("$src", (object?)blob ?? DBNull.Value), ("$c", resume["createdAt"]?.ToString() ?? now),
                    ("$u", resume["updatedAt"]?.ToString() ?? now));
            }
            if (!string.IsNullOrEmpty(plan.ResumesDefaultId))
                store.Exec("UPDATE resumes SET is_default = CASE WHEN id = $id THEN 1 ELSE 0 END", ("$id", plan.ResumesDefaultId));
            if (store.Scalar("SELECT id FROM resumes WHERE is_default = 1") is null)
            {
                var next = store.Scalar("SELECT id FROM resumes ORDER BY updated_at DESC LIMIT 1")?.ToString();
                if (next != null) store.Exec("UPDATE resumes SET is_default = 1 WHERE id = $id", ("$id", next));
            }

            if (plan.Profile != null)
                store.Exec("INSERT INTO profile(id, data) VALUES ('default', $d) ON CONFLICT(id) DO UPDATE SET data = excluded.data", ("$d", plan.Profile.ToJson()));

            foreach (var u in plan.Usage)
                store.Exec(@"INSERT OR IGNORE INTO usage(job_key, application_id, task, model, input_tokens, cache_read, cache_write, output_tokens, at, gid)
                    VALUES ($jk, $app, $t, $m, $i, $cr, $cw, $o, $at, $g)",
                    ("$jk", u["jobKey"]?.ToString()), ("$app", u["applicationId"]?.ToString()), ("$t", u["task"]?.ToString() ?? ""),
                    ("$m", u["model"]?.ToString() ?? ""), ("$i", Num(u["inputTokens"])), ("$cr", Num(u["cacheRead"])),
                    ("$cw", Num(u["cacheWrite"])), ("$o", Num(u["outputTokens"])), ("$at", u["at"]?.ToString() ?? now),
                    ("$g", u["gid"]?.ToString()));

            foreach (var (k, v) in plan.Kv) store.KvSet(k, v);

            foreach (var t in plan.Tombstones)
                store.Exec(@"INSERT INTO sync_tombstones(entity, id, match_key, deleted_at) VALUES ($e, $id, $m, $t)
                    ON CONFLICT(entity, id) DO UPDATE SET match_key = COALESCE(excluded.match_key, sync_tombstones.match_key),
                      deleted_at = MAX(excluded.deleted_at, sync_tombstones.deleted_at)",
                    ("$e", t["entity"]?.ToString()), ("$id", t["id"]?.ToString()), ("$m", t["matchKey"]?.ToString()), ("$t", t["deletedAt"]?.ToString()));
            foreach (var t in plan.TombstonesRemove)
                store.Exec("DELETE FROM sync_tombstones WHERE entity = $e AND id = $id", ("$e", t.Entity), ("$id", t.Id));
            foreach (var a in plan.Aliases)
                store.Exec("INSERT OR IGNORE INTO sync_aliases(entity, from_id, to_id, created_at) VALUES ($e, $f, $t, $c)",
                    ("$e", a["entity"]?.ToString()), ("$f", a["from"]?.ToString()), ("$t", a["to"]?.ToString()), ("$c", now));

            beforeCommit?.Invoke();
            return 0;
        });
        store.ReindexAll();
    }

    private static JsonArray Usage(Store store)
    {
        var usage = new JsonArray();
        foreach (var r in store.Query("SELECT * FROM usage"))
        {
            usage.Add(new JsonObject
            {
                ["gid"] = r["gid"]?.ToString(),
                ["jobKey"] = r["job_key"]?.ToString(),
                ["applicationId"] = r["application_id"]?.ToString(),
                ["task"] = r["task"]?.ToString(),
                ["model"] = r["model"]?.ToString(),
                ["inputTokens"] = Convert.ToInt64(r["input_tokens"] ?? 0),
                ["cacheRead"] = Convert.ToInt64(r["cache_read"] ?? 0),
                ["cacheWrite"] = Convert.ToInt64(r["cache_write"] ?? 0),
                ["outputTokens"] = Convert.ToInt64(r["output_tokens"] ?? 0),
                ["at"] = r["at"]?.ToString(),
            });
        }
        return usage;
    }

    private static JsonArray ToArr(List<JsonObject> list)
    {
        var a = new JsonArray();
        foreach (var x in list) a.Add(x);
        return a;
    }

    private static string Clip(JsonNode? v, int n)
    {
        var s = v?.ToString() ?? "";
        return s.Length <= n ? s : s[..n];
    }

    private static long Num(JsonNode? v) => (long)(v.AsNumber() ?? (double.TryParse(v.AsString(), System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0));

    private static object? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
