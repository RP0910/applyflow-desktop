using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Sync;

internal sealed class MergeOptions
{
    public required string Now { get; init; }
    public required Func<string?, string?> FileFor { get; init; }
    public bool ApplySettings { get; init; }
    public string? LastExportAt { get; init; }
}

internal sealed class MergePlan
{
    public List<JsonObject> AppsPut { get; } = [];
    public List<(string From, string To)> AppsRenames { get; } = [];
    public List<string> AppsRemove { get; } = [];
    public List<string> AppsTouched { get; } = [];
    public List<JsonObject> ContactsPut { get; } = [];
    public List<string> ContactsRemove { get; } = [];
    public List<JsonObject> DocumentsPut { get; } = [];
    public List<JsonObject> SessionsPut { get; } = [];
    public List<string> SessionsRemove { get; } = [];
    public List<JsonObject> ResearchPut { get; } = [];
    public List<JsonObject> ResumesPut { get; } = [];
    public List<string> ResumesRemove { get; } = [];
    public string? ResumesDefaultId { get; set; }
    public JsonObject? Profile { get; set; }
    public List<JsonObject> Usage { get; } = [];
    public JsonObject Kv { get; } = new();
    public List<JsonObject> Tombstones { get; } = [];
    public List<(string Entity, string Id)> TombstonesRemove { get; } = [];
    public List<JsonObject> Aliases { get; } = [];
    public JsonObject Report { get; } = EmptyReport();

    public bool IsEmpty =>
        AppsPut.Count == 0 && AppsRenames.Count == 0 && AppsRemove.Count == 0 &&
        ContactsPut.Count == 0 && ContactsRemove.Count == 0 && DocumentsPut.Count == 0 &&
        SessionsPut.Count == 0 && SessionsRemove.Count == 0 && ResearchPut.Count == 0 &&
        ResumesPut.Count == 0 && ResumesRemove.Count == 0 && Profile is null &&
        Usage.Count == 0 && Kv.Count == 0;

    public static JsonObject EmptyReport()
    {
        JsonObject Counts() => new()
        {
            ["added"] = 0,
            ["updated"] = 0,
            ["merged"] = 0,
            ["unchanged"] = 0,
            ["skipped"] = 0,
            ["deleted"] = 0,
            ["conflicts"] = 0,
        };
        return new JsonObject
        {
            ["entities"] = new JsonObject
            {
                ["applications"] = Counts(),
                ["contacts"] = Counts(),
                ["documents"] = Counts(),
                ["sessions"] = Counts(),
                ["companyResearch"] = Counts(),
                ["resumes"] = Counts(),
                ["profile"] = Counts(),
                ["usage"] = Counts(),
            },
            ["files"] = new JsonObject { ["added"] = 0, ["reused"] = 0, ["renamed"] = 0, ["missing"] = 0, ["skipped"] = 0 },
            ["conflicts"] = new JsonArray(),
            ["warnings"] = new JsonArray(),
            ["settingsApplied"] = false,
        };
    }
}

internal static class Merge
{
    private const long Day = 86_400_000;

    public static MergePlan MergeSnapshots(JsonObject local, JsonObject incoming, MergeOptions opt)
    {
        var plan = new MergePlan();
        var report = plan.Report;
        var conflictRecords = new HashSet<string>();
        void AddConflict(JsonObject c)
        {
            var conflicts = report["conflicts"]!.AsArray();
            if (conflicts.Count < 500) conflicts.Add(c);
            var k = $"{c["entity"]}|{c["id"]}";
            if (conflictRecords.Add(k)) Inc(report, c["entity"]!.ToString(), "conflicts");
        }

        var appAlias = new AliasMap("application", Arr(local["aliases"]));
        foreach (var a in Arr(incoming["aliases"]))
            if (Str(a, "entity") == "application") appAlias.Link(Str(a, "from"), Str(a, "to"));

        var tombs = new Dictionary<string, JsonObject>();
        var tombsByKey = new Dictionary<string, JsonObject>();
        string Tk(string e, string id) => $"{e}|{id}";
        void Remember(JsonObject t)
        {
            tombs[Tk(Str(t, "entity"), Str(t, "id"))] = t;
            var mk = StrOrNull(t, "matchKey");
            if (mk != null)
            {
                var key = Tk(Str(t, "entity"), mk);
                if (!tombsByKey.TryGetValue(key, out var cur) || string.CompareOrdinal(Str(cur, "deletedAt"), Str(t, "deletedAt")) < 0)
                    tombsByKey[key] = t;
            }
        }
        foreach (var t in Arr(local["tombstones"])) Remember(t);
        foreach (var t in Arr(incoming["tombstones"]))
        {
            var key = Tk(Str(t, "entity"), Str(t, "id"));
            if (!tombs.TryGetValue(key, out var cur) || string.CompareOrdinal(Str(cur, "deletedAt"), Str(t, "deletedAt")) < 0)
            {
                Remember(t);
                plan.Tombstones.Add(t);
            }
        }
        JsonObject? TombFor(string e, params string[] ids)
        {
            JsonObject? best = null;
            foreach (var id in ids)
            {
                if (tombs.TryGetValue(Tk(e, id), out var t) && (best is null || string.CompareOrdinal(Str(t, "deletedAt"), Str(best, "deletedAt")) > 0))
                    best = t;
            }
            return best;
        }
        string SinceFor(string? syncedAt) => MaxIso(syncedAt, opt.LastExportAt) ?? "";

        var slots = new Dictionary<string, Slot>();
        foreach (var e in Arr(local["applications"]))
        {
            var rec = Rec(e);
            var id = appAlias.Resolve(Str(rec, "id"));
            var entry = Entry(Clone(rec), Clock.Parse(e["clock"]) ?? Clock.Empty(), StrOrNull(e, "syncedAt"));
            rec = Rec(entry);
            rec["id"] = id;
            if (!slots.TryGetValue(id, out var cur))
            {
                slots[id] = new Slot { Entry = entry, LocalIds = [Str(e["record"], "id")], IsNew = false, Changed = Str(e["record"], "id") != id, Touched = false };
                continue;
            }
            cur.Entry = MergeApplication(cur.Entry, entry, SinceFor(StrOrNull(cur.Entry, "syncedAt"))).Entry;
            cur.LocalIds.Add(Str(e["record"], "id"));
            cur.Changed = true;
            Inc(report, "applications", "merged");
        }

        var index = new Dictionary<string, HashSet<string>>();
        var ctIndex = new Dictionary<string, HashSet<string>>();
        void IndexSlot(string id, JsonObject r)
        {
            void Add(Dictionary<string, HashSet<string>> m, string k)
            {
                if (!m.TryGetValue(k, out var set)) m[k] = set = [];
                set.Add(id);
            }
            var jk = Str(r, "jobKey");
            if (!string.IsNullOrEmpty(jk) && !jk.StartsWith("import:", StringComparison.Ordinal)) Add(index, $"jk:{jk}");
            var u = UrlKey(Str(r, "jobUrl"));
            if (u != null) Add(index, $"url:{u}");
            if (Norm(Str(r, "company")).Length > 0 && Norm(Str(r, "title")).Length > 0)
                Add(ctIndex, $"{Norm(Str(r, "company"))}|{Norm(Str(r, "title"))}");
        }
        foreach (var (id, s) in slots) IndexSlot(id, Rec(s.Entry));

        Slot? FindDuplicate(JsonObject r)
        {
            var keys = new List<string>();
            var jk = Str(r, "jobKey");
            if (!string.IsNullOrEmpty(jk) && !jk.StartsWith("import:", StringComparison.Ordinal)) keys.Add($"jk:{jk}");
            var u = UrlKey(Str(r, "jobUrl"));
            if (u != null) keys.Add($"url:{u}");
            foreach (var k in keys)
            {
                foreach (var id in index.GetValueOrDefault(k) ?? [])
                {
                    if (slots.TryGetValue(appAlias.Resolve(id), out var s) && !s.IsNew) return s;
                }
            }
            var ct = Norm(Str(r, "company")).Length > 0 && Norm(Str(r, "title")).Length > 0
                ? $"{Norm(Str(r, "company"))}|{Norm(Str(r, "title"))}" : null;
            if (ct is null) return null;
            var when = ParseMs(Str(r, "dateApplied").Length > 0 ? Str(r, "dateApplied") : Str(r, "datePrepared"));
            Slot? best = null;
            var bestGap = double.PositiveInfinity;
            foreach (var id in ctIndex.GetValueOrDefault(ct) ?? [])
            {
                if (!slots.TryGetValue(appAlias.Resolve(id), out var s) || s.IsNew) continue;
                var otherRec = Rec(s.Entry);
                var other = ParseMs(Str(otherRec, "dateApplied").Length > 0 ? Str(otherRec, "dateApplied") : Str(otherRec, "datePrepared"));
                var gap = Math.Abs(when - other);
                if (double.IsFinite(gap) && gap <= 14 * Day && gap < bestGap)
                {
                    best = s;
                    bestGap = gap;
                }
            }
            return best;
        }

        JsonObject WithLocalFiles(JsonObject r)
        {
            var copy = Clone(r);
            var files = new JsonArray();
            foreach (var f in (copy["files"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var item = Clone(f);
                var p = opt.FileFor(StrOrNull(f, "sha256"));
                item["absolutePath"] = p;
                if (p != null) { item["state"] = "complete"; item.Remove("error"); }
                else if (Str(f, "state") == "complete")
                {
                    item["state"] = "failed";
                    item["error"] = "The file was not in the imported data.";
                }
                files.Add(item);
            }
            copy["files"] = files;
            return copy;
        }

        foreach (var inc in Arr(incoming["applications"]))
        {
            var rec = Store.NormalizeApplication(WithLocalFiles(Rec(inc)));
            var label = AppLabel(rec);
            var id = appAlias.Resolve(Str(rec, "id"));
            var tomb = TombFor("application", Str(rec, "id"), id);
            if (tomb != null && string.CompareOrdinal(Str(tomb, "deletedAt"), Str(rec, "updatedAt")) >= 0)
            {
                Inc(report, "applications", "skipped");
                continue;
            }
            var slot = slots.GetValueOrDefault(id) ?? FindDuplicate(rec);
            if (slot is null)
            {
                JsonObject? byKey = null;
                if (!Str(rec, "jobKey").StartsWith("import:", StringComparison.Ordinal)) tombsByKey.TryGetValue(Tk("application", Str(rec, "jobKey")), out byKey);
                if (byKey != null && string.CompareOrdinal(Str(byKey, "deletedAt"), Str(rec, "updatedAt")) >= 0)
                {
                    Inc(report, "applications", "skipped");
                    continue;
                }
                if (tomb != null)
                {
                    AddConflict(Conflict("applications", id, label, null, "Deleted on this device", "Changed on the other device after that", "Restored the other device’s newer copy."));
                    plan.TombstonesRemove.Add(("application", Str(tomb, "id")));
                }
                rec["id"] = id;
                slots[id] = new Slot
                {
                    Entry = Entry(rec, Clock.Parse(inc["clock"]) ?? Clock.Empty(), opt.Now),
                    LocalIds = [],
                    IsNew = true,
                    Changed = true,
                    Touched = true,
                };
                Inc(report, "applications", "added");
                continue;
            }
            var before = slot.Entry;
            var dup = Str(Rec(before), "id") != id;
            var canon = dup ? appAlias.Link(Str(Rec(before), "id"), id) : id;
            var incomingRec = Clone(rec);
            incomingRec["id"] = Str(Rec(before), "id");
            var merged = MergeApplication(before, Entry(incomingRec, Clock.Parse(inc["clock"]) ?? Clock.Empty(), null), SinceFor(StrOrNull(before, "syncedAt")));
            Rec(merged.Entry)["id"] = canon;
            var changed = canon != Str(Rec(before), "id") || !Clock.Same(Rec(merged.Entry), Rec(before)) || !Clock.Same(merged.Entry["clock"], before["clock"]);
            if (canon != Str(Rec(before), "id"))
            {
                slots.Remove(Str(Rec(before), "id"));
                slots[canon] = slot;
            }
            merged.Entry["syncedAt"] = opt.Now;
            slot.Entry = merged.Entry;
            slot.Touched = true;
            if (changed) slot.Changed = true;
            if (dup) Inc(report, "applications", "merged");
            else if (changed) Inc(report, "applications", "updated");
            else Inc(report, "applications", "unchanged");
            foreach (var c in merged.Conflicts)
            {
                AddConflict(Conflict("applications", canon, label, Str(c, "field"), Str(c, "local"), Str(c, "incoming"),
                    Str(c, "chosen") == "incoming" ? "Used the other device’s value (changed more recently)." : "Kept this device’s value (changed more recently)."));
            }
        }

        foreach (var t in Arr(incoming["tombstones"]))
        {
            if (Str(t, "entity") != "application") continue;
            var id = appAlias.Resolve(Str(t, "id"));
            if (!slots.TryGetValue(id, out var slot) || slot.IsNew) continue;
            if (string.CompareOrdinal(Str(Rec(slot.Entry), "updatedAt"), Str(t, "deletedAt")) <= 0)
            {
                foreach (var lid in slot.LocalIds) plan.AppsRemove.Add(lid);
                slots.Remove(id);
                Inc(report, "applications", "deleted");
            }
            else
            {
                AddConflict(Conflict("applications", id, AppLabel(Rec(slot.Entry)), null, "Changed on this device", "Deleted on the other device before that change", "Kept it, because it changed here after it was deleted there."));
            }
        }

        foreach (var (id, slot) in slots)
        {
            if (slot.IsNew || slot.Changed) plan.AppsPut.Add(slot.Entry);
            else if (slot.Touched) plan.AppsTouched.Add(id);
            foreach (var lid in slot.LocalIds) if (lid != id) plan.AppsRenames.Add((lid, id));
        }
        var appIds = slots.Keys.ToHashSet();
        string? ResolveApp(string? id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var r = appAlias.Resolve(id);
            return appIds.Contains(r) ? r : null;
        }
        foreach (var a in appAlias.Added) plan.Aliases.Add(a);

        var removedApps = plan.AppsRemove.ToHashSet();
        var contactsById = new Dictionary<string, JsonObject>();
        var contactsByApp = new Dictionary<string, List<JsonObject>>();
        foreach (var c in Arr(local["contacts"]))
        {
            if (removedApps.Contains(Str(c, "applicationId"))) continue;
            var row = Clone(c);
            row["applicationId"] = appAlias.Resolve(Str(c, "applicationId"));
            contactsById[Str(c, "id")] = row;
            if (!contactsByApp.TryGetValue(Str(row, "applicationId"), out var list)) contactsByApp[Str(row, "applicationId")] = list = [];
            list.Add(row);
        }
        foreach (var inc in Arr(incoming["contacts"]))
        {
            var appId = ResolveApp(Str(inc, "applicationId"));
            var tomb = TombFor("contact", Str(inc, "id"));
            var stamp = Str(inc, "updatedAt").Length > 0 ? Str(inc, "updatedAt") : Str(inc, "createdAt");
            if (appId is null || (tomb != null && string.CompareOrdinal(Str(tomb, "deletedAt"), stamp) >= 0))
            {
                Inc(report, "contacts", "skipped");
                continue;
            }
            var c = Clone(inc);
            c["applicationId"] = appId;
            c["updatedAt"] = stamp;
            JsonObject? existing = contactsById.GetValueOrDefault(Str(c, "id"))
                ?? (contactsByApp.GetValueOrDefault(appId) ?? []).FirstOrDefault(x => ContactKeyMatch(x, c));
            if (existing is null)
            {
                plan.ContactsPut.Add(c);
                contactsById[Str(c, "id")] = c;
                if (!contactsByApp.TryGetValue(appId, out var list)) contactsByApp[appId] = list = [];
                list.Add(c);
                Inc(report, "contacts", "added");
                continue;
            }
            var cNewer = string.CompareOrdinal(Str(c, "updatedAt"), Str(existing, "updatedAt")) > 0;
            var newer = cNewer ? c : existing;
            var older = cNewer ? existing : c;
            var merged = Clone(existing);
            merged["name"] = First(Str(newer, "name"), Str(older, "name"));
            merged["role"] = First(Str(newer, "role"), Str(older, "role"));
            merged["phone"] = First(Str(newer, "phone"), Str(older, "phone"));
            merged["email"] = First(Str(newer, "email"), Str(older, "email"));
            merged["source"] = Str(existing, "source") == "you" || Str(c, "source") == "you" ? "you" : Str(existing, "source");
            merged["createdAt"] = MinIso(Str(existing, "createdAt"), Str(c, "createdAt")) ?? Str(existing, "createdAt");
            merged["updatedAt"] = MaxIso(Str(existing, "updatedAt"), Str(c, "updatedAt")) ?? Str(existing, "updatedAt");
            var isDup = Str(existing, "id") != Str(c, "id");
            var unchanged = new[] { "name", "role", "phone", "email", "source" }.All(k => Clock.Same(merged[k], existing[k]));
            if (!unchanged)
            {
                plan.ContactsPut.Add(merged);
                contactsById[Str(existing, "id")] = merged;
                var list = contactsByApp[appId];
                list[list.IndexOf(existing)] = merged;
            }
            if (isDup) Inc(report, "contacts", "merged");
            else if (!unchanged) Inc(report, "contacts", "updated");
            else Inc(report, "contacts", "unchanged");
        }
        foreach (var t in Arr(incoming["tombstones"]))
        {
            if (Str(t, "entity") != "contact") continue;
            if (!contactsById.TryGetValue(Str(t, "id"), out var c)) continue;
            var stamp = Str(c, "updatedAt").Length > 0 ? Str(c, "updatedAt") : Str(c, "createdAt");
            if (string.CompareOrdinal(stamp, Str(t, "deletedAt")) <= 0)
            {
                plan.ContactsRemove.Add(Str(c, "id"));
                Inc(report, "contacts", "deleted");
            }
        }

        var docById = new Dictionary<string, JsonObject>();
        var docByContent = new Dictionary<string, JsonObject>();
        var maxVersion = new Dictionary<string, int>();
        string ContentKey(JsonObject d) => $"{Str(d, "jobKey")}|{Str(d, "kind")}|{Sha1(Str(d, "json"))}";
        void TrackDoc(JsonObject d)
        {
            docById[Str(d, "id")] = d;
            docByContent[ContentKey(d)] = d;
            var vk = $"{Str(d, "jobKey")}|{Str(d, "kind")}";
            maxVersion[vk] = Math.Max(maxVersion.GetValueOrDefault(vk), Int(d, "version"));
        }
        foreach (var d in Arr(local["documents"])) TrackDoc(d);
        foreach (var inc in Arr(incoming["documents"]))
        {
            var appId = ResolveApp(StrOrNull(inc, "applicationId"));
            var filePath = opt.FileFor(StrOrNull(inc, "fileSha256"));
            if (docByContent.TryGetValue(ContentKey(inc), out var existing))
            {
                var merged = Clone(existing);
                merged["applicationId"] = StrOrNull(existing, "applicationId") ?? appId;
                merged["filePath"] = StrOrNull(existing, "filePath") ?? filePath;
                merged["format"] = StrOrNull(existing, "format") ?? StrOrNull(inc, "format");
                merged["engine"] = StrOrNull(existing, "engine") ?? StrOrNull(inc, "engine");
                merged["model"] = StrOrNull(existing, "model") ?? StrOrNull(inc, "model");
                merged["sentAt"] = MinIso(StrOrNull(existing, "sentAt"), StrOrNull(inc, "sentAt"));
                merged["createdAt"] = MinIso(Str(existing, "createdAt"), Str(inc, "createdAt")) ?? Str(existing, "createdAt");
                if (Clock.Same(merged, existing)) Inc(report, "documents", "unchanged");
                else
                {
                    plan.DocumentsPut.Add(merged);
                    TrackDoc(merged);
                    Inc(report, "documents", "updated");
                }
                continue;
            }
            var id = Str(inc, "id");
            var version = Int(inc, "version");
            if (docById.ContainsKey(id))
            {
                version = maxVersion.GetValueOrDefault($"{Str(inc, "jobKey")}|{Str(inc, "kind")}") + 1;
                id = $"{Str(inc, "jobKey")}|{Str(inc, "kind")}|v{version}";
                AddConflict(Conflict("documents", id, $"{(Str(inc, "kind") == "resume" ? "Resume" : "Cover letter")} for {Str(inc, "jobKey")}", "version",
                    $"version {Int(inc, "version")}", $"a different version {Int(inc, "version")}", $"Kept both; the other device’s copy is version {version} here."));
            }
            var row = Clone(inc);
            row["id"] = id;
            row["version"] = version;
            row["applicationId"] = appId;
            row["filePath"] = filePath;
            row.Remove("fileSha256");
            row.Remove("fileRelativePath");
            plan.DocumentsPut.Add(row);
            TrackDoc(row);
            Inc(report, "documents", "added");
        }

        var resumeMap = new Dictionary<string, string>();
        var resumesById = Arr(local["resumes"]).ToDictionary(r => Str(r["resume"], "id"), r => r);
        string ResumeContent(JsonObject r) => $"{Norm(Str(r["resume"], "name"))}|{Sha1(Str(r["resume"], "rawText"))}";
        var resumesByContent = Arr(local["resumes"]).GroupBy(ResumeContent).ToDictionary(g => g.Key, g => g.First());
        foreach (var inc in Arr(incoming["resumes"]))
        {
            var tomb = TombFor("resume", Str(inc["resume"], "id"));
            if (tomb != null && string.CompareOrdinal(Str(tomb, "deletedAt"), Str(inc["resume"], "updatedAt")) >= 0)
            {
                Inc(report, "resumes", "skipped");
                continue;
            }
            var mine = resumesById.GetValueOrDefault(Str(inc["resume"], "id")) ?? resumesByContent.GetValueOrDefault(ResumeContent(inc));
            if (mine is null)
            {
                var resume = Clone(inc["resume"]!.AsObject());
                resume["isDefault"] = false;
                var row = new JsonObject { ["resume"] = resume, ["sourceSha256"] = inc["sourceSha256"]?.DeepClone() };
                plan.ResumesPut.Add(row);
                resumesById[Str(resume, "id")] = row;
                resumesByContent[ResumeContent(row)] = row;
                Inc(report, "resumes", "added");
                continue;
            }
            if (Str(mine["resume"], "id") != Str(inc["resume"], "id"))
            {
                resumeMap[Str(inc["resume"], "id")] = Str(mine["resume"], "id");
                Inc(report, "resumes", "merged");
                continue;
            }
            JsonObject Strip(JsonObject r)
            {
                var copy = Clone(r["resume"]!.AsObject());
                copy["isDefault"] = false;
                return copy;
            }
            if (Clock.Same(Strip(mine), Strip(inc)) && StrOrNull(mine, "sourceSha256") == StrOrNull(inc, "sourceSha256"))
                Inc(report, "resumes", "unchanged");
            else if (string.CompareOrdinal(Str(inc["resume"], "updatedAt"), Str(mine["resume"], "updatedAt")) > 0)
            {
                var resume = Clone(inc["resume"]!.AsObject());
                resume["isDefault"] = mine["resume"]?["isDefault"].AsBool() == true;
                plan.ResumesPut.Add(new JsonObject { ["resume"] = resume, ["sourceSha256"] = inc["sourceSha256"]?.DeepClone() });
                Inc(report, "resumes", "updated");
            }
            else Inc(report, "resumes", "skipped");
        }
        foreach (var t in Arr(incoming["tombstones"]))
        {
            if (Str(t, "entity") != "resume") continue;
            var mine = Arr(local["resumes"]).FirstOrDefault(r => Str(r["resume"], "id") == Str(t, "id"));
            if (mine != null && string.CompareOrdinal(Str(mine["resume"], "updatedAt"), Str(t, "deletedAt")) <= 0)
            {
                plan.ResumesRemove.Add(Str(t, "id"));
                Inc(report, "resumes", "deleted");
            }
        }
        if (Arr(local["resumes"]).Count == 0)
            plan.ResumesDefaultId = Arr(incoming["resumes"]).FirstOrDefault(r => r["resume"]?["isDefault"].AsBool() == true)?["resume"]?["id"]?.ToString();

        var sessionsByKey = Arr(local["sessions"]).ToDictionary(s => Str(s, "jobKey"), s => s);
        foreach (var inc in Arr(incoming["sessions"]))
        {
            var tomb = TombFor("session", Str(inc, "jobKey"));
            if (tomb != null && string.CompareOrdinal(Str(tomb, "deletedAt"), Str(inc, "updatedAt")) >= 0)
            {
                Inc(report, "sessions", "skipped");
                continue;
            }
            var s = Clone(inc);
            s["applicationId"] = ResolveApp(StrOrNull(inc, "applicationId"));
            if (StrOrNull(inc, "resumeId") is { } resumeId && resumeMap.TryGetValue(resumeId, out var mapped)) s["resumeId"] = mapped;
            if (!sessionsByKey.TryGetValue(Str(s, "jobKey"), out var mine))
            {
                plan.SessionsPut.Add(s);
                Inc(report, "sessions", "added");
            }
            else if (Clock.Same(mine, s)) Inc(report, "sessions", "unchanged");
            else if (string.CompareOrdinal(Str(s, "updatedAt"), Str(mine, "updatedAt")) > 0)
            {
                plan.SessionsPut.Add(s);
                Inc(report, "sessions", "updated");
            }
            else Inc(report, "sessions", "skipped");
        }
        foreach (var t in Arr(incoming["tombstones"]))
        {
            if (Str(t, "entity") != "session") continue;
            if (!sessionsByKey.TryGetValue(Str(t, "id"), out var mine)) continue;
            if (string.CompareOrdinal(Str(mine, "updatedAt"), Str(t, "deletedAt")) <= 0 && !plan.SessionsPut.Any(s => Str(s, "jobKey") == Str(t, "id")))
            {
                plan.SessionsRemove.Add(Str(t, "id"));
                Inc(report, "sessions", "deleted");
            }
        }
        var researchByKey = Arr(local["companyResearch"]).ToDictionary(r => Str(r, "jobKey"), r => r);
        foreach (var inc in Arr(incoming["companyResearch"]))
        {
            var tomb = TombFor("session", Str(inc, "jobKey"));
            if (tomb != null && string.CompareOrdinal(Str(tomb, "deletedAt"), Str(inc, "updatedAt")) >= 0)
            {
                Inc(report, "companyResearch", "skipped");
                continue;
            }
            if (!researchByKey.TryGetValue(Str(inc, "jobKey"), out var mine))
            {
                plan.ResearchPut.Add(inc);
                Inc(report, "companyResearch", "added");
            }
            else if (Clock.Same(mine["data"], inc["data"])) Inc(report, "companyResearch", "unchanged");
            else if (string.CompareOrdinal(Str(inc, "updatedAt"), Str(mine, "updatedAt")) > 0)
            {
                plan.ResearchPut.Add(inc);
                Inc(report, "companyResearch", "updated");
            }
            else Inc(report, "companyResearch", "skipped");
        }

        if (incoming["profile"] is JsonObject incomingProfile)
        {
            if (local["profile"] is not JsonObject localProfile)
            {
                plan.Profile = incomingProfile;
                Inc(report, "profile", "added");
            }
            else
            {
                var merged = MergeProfile(localProfile, incomingProfile);
                if (Clock.Same(merged, localProfile)) Inc(report, "profile", "unchanged");
                else
                {
                    plan.Profile = merged;
                    Inc(report, "profile", "updated");
                }
            }
        }

        var gids = Arr(local["usage"]).Select(u => Str(u, "gid")).ToHashSet();
        foreach (var u in Arr(incoming["usage"]))
        {
            if (string.IsNullOrEmpty(Str(u, "gid")) || gids.Contains(Str(u, "gid")))
            {
                Inc(report, "usage", "unchanged");
                continue;
            }
            gids.Add(Str(u, "gid"));
            var row = Clone(u);
            var appId = StrOrNull(u, "applicationId");
            row["applicationId"] = appId != null ? appAlias.Resolve(appId) : null;
            plan.Usage.Add(row);
            Inc(report, "usage", "added");
        }

        var localRem = local["kv"]?[Paths.RemindersKey] as JsonObject ?? new JsonObject();
        var incRem = incoming["kv"]?[Paths.RemindersKey] as JsonObject ?? new JsonObject();
        var rem = Clone(localRem);
        var remChanged = false;
        foreach (var (id, r) in incRem)
        {
            var appId = ResolveApp(id);
            if (appId != null && rem[appId] is null && rem[id] is null && r is JsonObject ro && ro["whenIso"].AsString() is { } whenIso)
            {
                rem[appId] = new JsonObject { ["whenIso"] = whenIso, ["label"] = ro["label"]?.ToString() ?? "" };
                remChanged = true;
            }
        }
        if (remChanged) plan.Kv[Paths.RemindersKey] = rem;
        if (incoming["kv"] is JsonObject incKv)
        {
            foreach (var (k, _) in incKv)
            {
                if (!k.StartsWith(Local.PostingMarkerPrefix, StringComparison.Ordinal)) continue;
                var appId = ResolveApp(k[Local.PostingMarkerPrefix.Length..]);
                if (appId != null && local["kv"]?[Local.PostingMarkerPrefix + appId] is null)
                    plan.Kv[Local.PostingMarkerPrefix + appId] = true;
            }
        }
        if (opt.ApplySettings && incoming["kv"]?[Paths.SettingsKey] is JsonObject theirsRaw)
        {
            var theirs = Clone(theirsRaw);
            foreach (var k in Local.DeviceSettings) theirs.Remove(k);
            var mine = local["kv"]?[Paths.SettingsKey] as JsonObject ?? new JsonObject();
            var merged = Clone(mine);
            foreach (var (k, v) in theirs) merged[k] = v?.DeepClone();
            plan.Kv[Paths.SettingsKey] = merged;
            report["settingsApplied"] = true;
        }

        return plan;
    }

    public static (JsonObject Entry, List<JsonObject> Conflicts) MergeApplication(JsonObject a, JsonObject b, string since)
    {
        var ra = Rec(a);
        var rb = Rec(b);
        var ca = Clock.Parse(a["clock"]) ?? Clock.Empty();
        var cb = Clock.Parse(b["clock"]) ?? Clock.Empty();
        var outRec = Clone(ra);
        var clockFields = new JsonObject();
        var removed = Clone(ca["removedNotes"] as JsonObject ?? new JsonObject());
        foreach (var (k, t) in cb["removedNotes"] as JsonObject ?? [])
            removed[k] = MaxIso(removed[k]?.ToString(), t?.ToString()) ?? t?.ToString();
        var conflicts = new List<JsonObject>();

        foreach (var f in Clock.AppFields)
        {
            var va = ra[f];
            var vb = rb[f];
            var ta = ca["fields"]?[f]?.ToString();
            var tb = cb["fields"]?[f]?.ToString();
            if (f == "datePrepared")
            {
                outRec[f] = MinIso(va?.ToString(), vb?.ToString()) ?? va?.DeepClone();
                var t = MaxIso(ta, tb);
                if (t != null) clockFields[f] = t;
                continue;
            }
            if (Clock.Same(va, vb))
            {
                outRec[f] = va?.DeepClone();
                var t = MaxIso(ta, tb);
                if (t != null) clockFields[f] = t;
                continue;
            }
            var tA = ta ?? Str(ra, "updatedAt");
            var tB = tb ?? Str(rb, "updatedAt");
            bool pickB;
            if ((ta is null || tb is null) && EmptyVal(va) != EmptyVal(vb)) pickB = EmptyVal(va);
            else pickB = string.CompareOrdinal(tB, tA) > 0 || (tB == tA && string.CompareOrdinal(Canon.Stringify(vb), Canon.Stringify(va)) > 0);
            outRec[f] = (pickB ? vb : va)?.DeepClone();
            var tw = pickB ? tb : ta;
            if (tw != null) clockFields[f] = tw;
            if (!EmptyVal(va) && !EmptyVal(vb) && string.CompareOrdinal(tA, since) > 0 && string.CompareOrdinal(tB, since) > 0)
                conflicts.Add(new JsonObject { ["field"] = f, ["local"] = Show(va), ["incoming"] = Show(vb), ["chosen"] = pickB ? "incoming" : "local" });
        }

        var notesA = ra["notes"] as JsonArray ?? [];
        var notesB = rb["notes"] as JsonArray ?? [];
        var noteIds = notesA.Select(n => n?["id"]?.ToString() ?? "").ToHashSet();
        var noteSig = notesA.Select(n => $"{n?["createdAt"]}|{n?["text"]}").ToHashSet();
        var notes = new JsonArray();
        foreach (var n in notesA) notes.Add(n?.DeepClone());
        var addedNote = false;
        foreach (var n in notesB.OfType<JsonObject>())
        {
            if (noteIds.Contains(Str(n, "id")) || noteSig.Contains($"{Str(n, "createdAt")}|{Str(n, "text")}")) continue;
            notes.Add(Clone(n));
            noteIds.Add(Str(n, "id"));
            addedNote = true;
        }
        var kept = new JsonArray();
        foreach (var n in notes.OfType<JsonObject>())
            if (removed[Str(n, "id")] is null) kept.Add(Clone(n));
        if (addedNote)
        {
            var sorted = kept.OfType<JsonObject>().OrderBy(n => Str(n, "createdAt"), StringComparer.Ordinal).ToList();
            kept = [];
            foreach (var n in sorted) kept.Add(Clone(n)); // a node can belong to only one list
        }
        outRec["notes"] = kept;

        var histA = ra["stageHistory"] as JsonArray ?? [];
        var histB = rb["stageHistory"] as JsonArray ?? [];
        var stageKeys = histA.Select(h => $"{h?["stage"]}|{h?["at"]}").ToHashSet();
        var history = new JsonArray();
        foreach (var h in histA) history.Add(h?.DeepClone());
        var addedStage = false;
        foreach (var h in histB.OfType<JsonObject>())
        {
            var k = $"{Str(h, "stage")}|{Str(h, "at")}";
            if (!stageKeys.Add(k)) continue;
            history.Add(Clone(h));
            addedStage = true;
        }
        if (addedStage)
        {
            var sorted = history.OfType<JsonObject>().OrderBy(h => Str(h, "at"), StringComparer.Ordinal).ToList();
            history = [];
            foreach (var h in sorted) history.Add(Clone(h));
        }
        outRec["stageHistory"] = history;

        string FileKey(JsonObject f) => $"{Str(f, "kind")}|{Str(f, "format")}|{Str(f, "relativePath")}";
        var files = new JsonArray();
        foreach (var f in (ra["files"] as JsonArray ?? []).OfType<JsonObject>()) files.Add(Clone(f));
        var byKey = new Dictionary<string, int>();
        for (var i = 0; i < files.Count; i++) byKey[FileKey(files[i]!.AsObject())] = i;
        foreach (var f in (rb["files"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (!byKey.TryGetValue(FileKey(f), out var i))
            {
                byKey[FileKey(f)] = files.Count;
                files.Add(Clone(f));
                continue;
            }
            var mine = files[i]!.AsObject();
            if (string.IsNullOrEmpty(StrOrNull(mine, "absolutePath")) && !string.IsNullOrEmpty(StrOrNull(f, "absolutePath")))
            {
                var next = Clone(mine);
                next["absolutePath"] = f["absolutePath"]?.DeepClone();
                next["state"] = f["state"]?.DeepClone();
                next["sha256"] = f["sha256"]?.DeepClone() ?? mine["sha256"]?.DeepClone();
                files[i] = next;
            }
        }
        outRec["files"] = files;
        outRec["createdAt"] = MinIso(Str(ra, "createdAt"), Str(rb, "createdAt")) ?? Str(ra, "createdAt");
        outRec["updatedAt"] = MaxIso(Str(ra, "updatedAt"), Str(rb, "updatedAt")) ?? Str(ra, "updatedAt");
        return (Entry(outRec, new JsonObject { ["fields"] = clockFields, ["removedNotes"] = removed }, StrOrNull(a, "syncedAt")), conflicts);
    }

    private static JsonObject MergeProfile(JsonObject a, JsonObject b)
    {
        var bNewer = string.CompareOrdinal(Str(b, "updatedAt"), Str(a, "updatedAt")) > 0;
        var newer = bNewer ? b : a;
        var older = bNewer ? a : b;
        var outObj = Clone(older);
        foreach (var (k, v) in newer) outObj[k] = v?.DeepClone();
        foreach (var k in outObj.Select(p => p.Key).ToList())
            if (EmptyVal(newer[k]) && !EmptyVal(older[k])) outObj[k] = older[k]?.DeepClone();
        var answers = new Dictionary<string, JsonObject>();
        string Stamp(JsonObject x) => MaxIso(StrOrNull(x, "lastUsedAt"), StrOrNull(x, "approvedAt")) ?? "";
        foreach (var list in new[] { a["approvedAnswers"] as JsonArray ?? [], b["approvedAnswers"] as JsonArray ?? [] })
        {
            foreach (var ans in list.OfType<JsonObject>())
            {
                if (!answers.TryGetValue(Str(ans, "id"), out var cur)) answers[Str(ans, "id")] = Clone(ans);
                else
                {
                    var win = string.CompareOrdinal(Stamp(ans), Stamp(cur)) > 0 ? ans : cur;
                    var copy = Clone(win);
                    // Only written when one side has a count, so an answer that was never used stays identical on both computers.
                    var uses = Math.Max(Int(cur, "useCount"), Int(ans, "useCount"));
                    if (uses > 0) copy["useCount"] = uses;
                    answers[Str(ans, "id")] = copy;
                }
            }
        }
        var arr = new JsonArray();
        foreach (var ans in answers.Values) arr.Add(ans);
        outObj["approvedAnswers"] = arr;
        outObj["updatedAt"] = MaxIso(Str(a, "updatedAt"), Str(b, "updatedAt")) ?? Str(a, "updatedAt");
        return outObj;
    }

    private static bool ContactKeyMatch(JsonObject a, JsonObject b)
    {
        var pa = string.IsNullOrEmpty(Str(a, "phone")) ? "" : Contacts.PhoneDigits(Str(a, "phone"));
        var pb = string.IsNullOrEmpty(Str(b, "phone")) ? "" : Contacts.PhoneDigits(Str(b, "phone"));
        if (pa.Length > 0 && pb.Length > 0 && Tail(pa) == Tail(pb)) return true;
        if (!string.IsNullOrEmpty(Str(a, "email")) && !string.IsNullOrEmpty(Str(b, "email")) &&
            string.Equals(Str(a, "email"), Str(b, "email"), StringComparison.OrdinalIgnoreCase)) return true;
        return pa.Length == 0 && pb.Length == 0 && string.IsNullOrEmpty(Str(a, "email")) && string.IsNullOrEmpty(Str(b, "email"))
               && Norm(Str(a, "name")).Length > 0 && Norm(Str(a, "name")) == Norm(Str(b, "name")) && Norm(Str(a, "role")) == Norm(Str(b, "role"));
    }

    private static string Tail(string d) => d.Length <= 10 ? d : d[^10..];
    private static bool EmptyVal(JsonNode? v) =>
        v is null || v.GetValueKind() == System.Text.Json.JsonValueKind.Null ||
        (v is JsonValue jv && jv.TryGetValue<string>(out var s) && (s == "" || s == "unknown")) ||
        (v is JsonArray a && a.Count == 0);
    private static string Show(JsonNode? v)
    {
        var s = v is JsonValue jv && jv.TryGetValue<string>(out var str) ? str : Canon.Stringify(v);
        return s.Length > 140 ? s[..137] + "…" : s;
    }
    private static string Norm(string? s) => Regex.Replace((s ?? "").ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
    private static string? UrlKey(string u)
    {
        if (!Regex.IsMatch(u ?? "", @"^https?://", RegexOptions.IgnoreCase)) return null;
        return NormalizeJobUrl(u!).ToLowerInvariant();
    }
    public static string NormalizeJobUrl(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var url)) return rawUrl.Trim();
        var host = url.Host.ToLowerInvariant();
        if (host == "dice.com") host = "www.dice.com";
        var path = url.AbsolutePath;
        if (path.EndsWith('/')) path = path[..^1];
        return $"{url.Scheme}://{host}{(url.IsDefaultPort ? "" : $":{url.Port}")}{path}";
    }
    private static string AppLabel(JsonObject r) => $"{(string.IsNullOrEmpty(Str(r, "title")) ? "Untitled role" : Str(r, "title"))} at {(string.IsNullOrEmpty(Str(r, "company")) ? "unknown company" : Str(r, "company"))}";
    private static string Sha1(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
    /// <summary>Milliseconds since 1970. A date without a time counts as UTC, as in JavaScript.</summary>
    private static double ParseMs(string iso) =>
        DateTimeOffset.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d.ToUnixTimeMilliseconds() : double.NaN;
    private static string? MaxIso(string? a, string? b) => string.CompareOrdinal(a ?? "", b ?? "") >= 0 ? a : b;
    private static string? MinIso(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a)) return string.IsNullOrEmpty(b) ? null : b;
        if (string.IsNullOrEmpty(b)) return a;
        return string.CompareOrdinal(a, b) <= 0 ? a : b;
    }
    private static string First(string a, string b) => string.IsNullOrEmpty(a) ? b : a;
    private static JsonObject Entry(JsonObject record, JsonObject clock, string? syncedAt) =>
        new() { ["record"] = record, ["clock"] = clock, ["syncedAt"] = syncedAt };
    private static JsonObject Rec(JsonObject e) => e["record"] as JsonObject ?? e;
    private static JsonObject Clone(JsonObject o) => o.DeepClone()!.AsObject();
    private static List<JsonObject> Arr(JsonNode? n) => (n as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
    private static string Str(JsonNode? n, string k) => n?[k]?.ToString() ?? "";
    private static string? StrOrNull(JsonNode? n, string k)
    {
        var v = n?[k];
        if (v is null || v.GetValueKind() == System.Text.Json.JsonValueKind.Null) return null;
        var s = v.ToString();
        return string.IsNullOrEmpty(s) ? null : s;
    }
    private static int Int(JsonNode? n, string k) => n?[k].AsInt() ?? 0;
    private static void Inc(JsonObject report, string entity, string field)
    {
        var e = report["entities"]![entity]!.AsObject();
        e[field] = (e[field]?.GetValue<int>() ?? 0) + 1;
    }
    private static JsonObject Conflict(string entity, string id, string label, string? field, string local, string incoming, string resolution) => new()
    {
        ["entity"] = entity,
        ["id"] = id,
        ["label"] = label,
        ["field"] = field,
        ["local"] = local,
        ["incoming"] = incoming,
        ["resolution"] = resolution,
    };

    private sealed class Slot
    {
        public required JsonObject Entry { get; set; }
        public required HashSet<string> LocalIds { get; init; }
        public bool IsNew { get; init; }
        public bool Changed { get; set; }
        public bool Touched { get; set; }
    }

    private sealed class AliasMap
    {
        private readonly Dictionary<string, string> _parent = [];
        public List<JsonObject> Added { get; } = [];
        private readonly string _entity;
        public AliasMap(string entity, List<JsonObject> list)
        {
            _entity = entity;
            foreach (var a in list) if (Str(a, "entity") == entity) Link(Str(a, "from"), Str(a, "to"), false);
        }
        public string Resolve(string id)
        {
            var cur = id;
            for (var i = 0; i < 64; i++)
            {
                if (!_parent.TryGetValue(cur, out var next) || next == cur) break;
                cur = next;
            }
            return cur;
        }
        public string Link(string a, string b, bool record = true)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return string.IsNullOrEmpty(a) ? b : a;
            var ra = Resolve(a);
            var rb = Resolve(b);
            if (ra == rb) return ra;
            var (lo, hi) = string.CompareOrdinal(ra, rb) < 0 ? (ra, rb) : (rb, ra);
            _parent[hi] = lo;
            if (record) Added.Add(new JsonObject { ["entity"] = _entity, ["from"] = hi, ["to"] = lo });
            return lo;
        }
    }
}
