using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;
using ApplyFlow.Desktop.Sync;
using Microsoft.Data.Sqlite;

namespace ApplyFlow.Desktop.Data;

internal sealed class Store : IDisposable
{
    public const int SchemaVersion = 2;
    private readonly SqliteConnection _db;
    private readonly object _gate = new();

    public Store(string path)
    {
        Path = path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _db = new SqliteConnection(ConnectionString(path));
        _db.Open();
        Exec("PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;");
        Migrate();
    }

    public string Path { get; }

    public static string ConnectionString(string path, bool readOnly = false) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        Pooling = false,
    }.ToString();

    public string DeviceId =>
        Scalar("SELECT value FROM meta WHERE key = 'device_id'")?.ToString() ?? "";

    public string? MetaGet(string key) => Scalar("SELECT value FROM meta WHERE key = $k", ("$k", key))?.ToString();

    public void MetaSet(string key, string value) =>
        Exec("INSERT INTO meta(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value", ("$k", key), ("$v", value));

    public T InTransaction<T>(Func<T> fn) => Tx(fn);

    public void Dispose()
    {
        lock (_gate) _db.Dispose();
    }

    public object? KvGet(string key)
    {
        var raw = Scalar("SELECT value FROM kv WHERE key = $k", ("$k", key))?.ToString();
        return raw is null ? null : JsonUtil.ToPlain(JsonUtil.ParseNode(raw));
    }

    public JsonNode? KvGetNode(string key)
    {
        var raw = Scalar("SELECT value FROM kv WHERE key = $k", ("$k", key))?.ToString();
        return raw is null ? null : JsonUtil.ParseNode(raw);
    }

    public void KvSet(string key, object? value)
    {
        if (value is null)
        {
            KvRemove(key);
            return;
        }
        Exec("INSERT INTO kv(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ("$k", key), ("$v", JsonUtil.Stringify(value)));
    }

    public void KvRemove(string key) => Exec("DELETE FROM kv WHERE key = $k", ("$k", key));

    public List<object> ListResumes() =>
        Query("SELECT * FROM resumes ORDER BY is_default DESC, updated_at DESC").Select(ResumeFromRow).Cast<object>().ToList();

    public object? GetResume(string id)
    {
        var row = Query("SELECT * FROM resumes WHERE id = $id", ("$id", id)).FirstOrDefault();
        return row is null ? null : ResumeFromRow(row);
    }

    public object SaveResume(JsonObject resume)
    {
        return Tx(() =>
        {
            var count = Convert.ToInt32(Scalar("SELECT COUNT(*) FROM resumes") ?? 0);
            var id = Str(resume, "id");
            resume["updatedAt"] = JsonUtil.Now();
            if (count == 0 || (count == 1 && Scalar("SELECT id FROM resumes WHERE id = $id", ("$id", id)) != null))
                resume["isDefault"] = true;
            var isDefault = resume["isDefault"].AsBool() == true;
            if (isDefault) Exec("UPDATE resumes SET is_default = 0 WHERE id <> $id", ("$id", id));

            byte[]? bytes = DecodeBytes(resume["sourceData"]);
            var rest = resume.DeepClone()!.AsObject();
            rest["sourceData"] = null;
            Exec(@"INSERT INTO resumes(id, name, is_default, data, source_data, created_at, updated_at)
                   VALUES ($id, $name, $def, $data, $src, $c, $u)
                   ON CONFLICT(id) DO UPDATE SET name = excluded.name, is_default = excluded.is_default, data = excluded.data,
                     source_data = excluded.source_data, updated_at = excluded.updated_at",
                ("$id", id), ("$name", Str(resume, "name")), ("$def", isDefault ? 1 : 0),
                ("$data", rest.ToJson()), ("$src", (object?)bytes ?? DBNull.Value),
                ("$c", Str(resume, "createdAt")), ("$u", Str(resume, "updatedAt")));
            Untombstone("resume", id);
            return ResumeFromRow(Query("SELECT * FROM resumes WHERE id = $id", ("$id", id)).First())!;
        });
    }

    public void SetDefaultResume(string id) =>
        Exec("UPDATE resumes SET is_default = CASE WHEN id = $id THEN 1 ELSE 0 END", ("$id", id));

    public void DeleteResume(string id)
    {
        Tx(() =>
        {
            var wasDefault = Scalar("SELECT is_default FROM resumes WHERE id = $id", ("$id", id));
            Exec("DELETE FROM resumes WHERE id = $id", ("$id", id));
            Tombstone("resume", id);
            if (Convert.ToInt32(wasDefault ?? 0) == 1)
            {
                var next = Scalar("SELECT id FROM resumes ORDER BY updated_at DESC LIMIT 1")?.ToString();
                if (next != null) Exec("UPDATE resumes SET is_default = 1 WHERE id = $id", ("$id", next));
            }
            return 0;
        });
    }

    public object? GetProfile()
    {
        var raw = Scalar("SELECT data FROM profile WHERE id = 'default'")?.ToString();
        return raw is null ? null : JsonUtil.ToPlain(JsonUtil.ParseNode(raw));
    }

    public JsonObject? GetProfileObject()
    {
        var raw = Scalar("SELECT data FROM profile WHERE id = 'default'")?.ToString();
        return raw is null ? null : JsonUtil.ParseNode(raw) as JsonObject;
    }

    public object SaveProfile(JsonObject profile)
    {
        Address.WithSyncedLocation(profile);
        profile["updatedAt"] = JsonUtil.Now();
        Exec("INSERT INTO profile(id, data) VALUES ('default', $d) ON CONFLICT(id) DO UPDATE SET data = excluded.data",
            ("$d", profile.ToJson()));
        return JsonUtil.ToPlain(profile)!;
    }

    public List<object> ListSiteCredentials() =>
        Query("SELECT host, url, email, password, updated_at FROM site_credentials ORDER BY host")
            .Select(CredFromRow).Cast<object>().ToList();

    public object? GetSiteCredential(string host)
    {
        var row = Query("SELECT host, url, email, password, updated_at FROM site_credentials WHERE host = $h",
            ("$h", host.ToLowerInvariant())).FirstOrDefault();
        return row is null ? null : CredFromRow(row);
    }

    public object SaveSiteCredential(JsonObject c)
    {
        var host = Str(c, "host").ToLowerInvariant();
        var updated = JsonUtil.Now();
        Exec(@"INSERT INTO site_credentials(host, url, email, password, updated_at) VALUES ($h, $u, $e, $p, $t)
               ON CONFLICT(host) DO UPDATE SET url = excluded.url, email = excluded.email, password = excluded.password, updated_at = excluded.updated_at",
            ("$h", host), ("$u", Str(c, "url")), ("$e", Str(c, "email")), ("$p", Str(c, "password")), ("$t", updated));
        c["host"] = host;
        c["updatedAt"] = updated;
        return JsonUtil.ToPlain(c)!;
    }

    public void DeleteSiteCredential(string host) =>
        Exec("DELETE FROM site_credentials WHERE host = $h", ("$h", host.ToLowerInvariant()));

    public object? GetSession(string jobKey)
    {
        var raw = Scalar("SELECT data FROM sessions WHERE job_key = $k", ("$k", jobKey))?.ToString();
        return raw is null ? null : JsonUtil.ToPlain(JsonUtil.ParseNode(raw));
    }

    public JsonObject? GetSessionObject(string jobKey)
    {
        var raw = Scalar("SELECT data FROM sessions WHERE job_key = $k", ("$k", jobKey))?.ToString();
        return raw is null ? null : JsonUtil.ParseNode(raw) as JsonObject;
    }

    public object SaveSession(JsonObject s)
    {
        s["updatedAt"] = JsonUtil.Now();
        var jobKey = Str(s, "jobKey");
        Exec(@"INSERT INTO sessions(job_key, data, updated_at) VALUES ($k, $d, $u)
               ON CONFLICT(job_key) DO UPDATE SET data = excluded.data, updated_at = excluded.updated_at",
            ("$k", jobKey), ("$d", s.ToJson()), ("$u", Str(s, "updatedAt")));
        Untombstone("session", jobKey);
        var appId = s["applicationId"].AsString();
        if (!string.IsNullOrEmpty(appId)) Reindex(appId);
        return JsonUtil.ToPlain(s)!;
    }

    public object? LatestSession(double withinMs)
    {
        var cutoff = JsonUtil.Iso(DateTime.UtcNow.AddMilliseconds(-withinMs));
        var raw = Scalar("SELECT data FROM sessions WHERE updated_at >= $c ORDER BY updated_at DESC LIMIT 1", ("$c", cutoff))?.ToString();
        return raw is null ? null : JsonUtil.ToPlain(JsonUtil.ParseNode(raw));
    }

    public void DeleteSession(string jobKey)
    {
        Tx(() =>
        {
            if (Scalar("SELECT 1 FROM sessions WHERE job_key = $k", ("$k", jobKey)) != null)
                Tombstone("session", jobKey, jobKey);
            Exec("DELETE FROM sessions WHERE job_key = $k", ("$k", jobKey));
            Exec("DELETE FROM company_research WHERE job_key = $k", ("$k", jobKey));
            return 0;
        });
    }

    public object? GetCompanyResearch(string jobKey)
    {
        var raw = Scalar("SELECT data FROM company_research WHERE job_key = $k", ("$k", jobKey))?.ToString();
        return raw is null ? null : JsonUtil.ToPlain(JsonUtil.ParseNode(raw));
    }

    public object SaveCompanyResearch(string jobKey, JsonNode research)
    {
        Exec(@"INSERT INTO company_research(job_key, data, updated_at) VALUES ($k, $d, $u)
               ON CONFLICT(job_key) DO UPDATE SET data = excluded.data, updated_at = excluded.updated_at",
            ("$k", jobKey), ("$d", research.ToJson()), ("$u", JsonUtil.Now()));
        return JsonUtil.ToPlain(research)!;
    }

    public List<object> ListApplications() =>
        Query("SELECT data FROM applications ORDER BY COALESCE(date_applied, date_prepared) DESC")
            .Select(r => JsonUtil.ToPlain(JsonUtil.ParseNode(r["data"]?.ToString()))!).ToList();

    public object? GetApplication(string id)
    {
        var raw = Scalar("SELECT data FROM applications WHERE id = $id", ("$id", id))?.ToString();
        return raw is null ? null : JsonUtil.ToPlain(JsonUtil.ParseNode(raw));
    }

    public JsonObject? GetApplicationObject(string id)
    {
        var raw = Scalar("SELECT data FROM applications WHERE id = $id", ("$id", id))?.ToString();
        return raw is null ? null : JsonUtil.ParseNode(raw) as JsonObject;
    }

    public List<object> ApplicationsByJobKey(string jobKey) =>
        Query("SELECT data FROM applications WHERE job_key = $k", ("$k", jobKey))
            .Select(r => JsonUtil.ToPlain(JsonUtil.ParseNode(r["data"]?.ToString()))!).ToList();

    public object SaveApplication(JsonObject record)
    {
        var next = NormalizeApplication(record);
        next["updatedAt"] = JsonUtil.Now();
        Tx(() =>
        {
            PutApplication(next);
            AddPostingContacts(next);
            Reindex(Str(next, "id"));
            return 0;
        });
        return JsonUtil.ToPlain(next)!;
    }

    public void DeleteApplication(string id)
    {
        Tx(() =>
        {
            var jk = Scalar("SELECT job_key FROM applications WHERE id = $id", ("$id", id))?.ToString();
            if (jk != null) Tombstone("application", id, jk);
            foreach (var c in Query("SELECT id FROM contacts WHERE application_id = $id", ("$id", id)))
                Tombstone("contact", c["id"]?.ToString() ?? "");
            Exec("DELETE FROM applications WHERE id = $id", ("$id", id));
            Exec("DELETE FROM contacts WHERE application_id = $id", ("$id", id));
            Exec("DELETE FROM search WHERE application_id = $id", ("$id", id));
            Exec("UPDATE documents SET application_id = NULL WHERE application_id = $id", ("$id", id));
            return 0;
        });
    }

    public int ImportApplications(JsonArray records)
    {
        Tx(() =>
        {
            foreach (var item in records)
            {
                if (item is not JsonObject rec) continue;
                var next = NormalizeApplication(rec);
                PutApplication(next);
                Reindex(Str(next, "id"));
            }
            return 0;
        });
        return records.Count;
    }

    public List<object> ListContacts(string applicationId) =>
        Query("SELECT * FROM contacts WHERE application_id = $id ORDER BY source DESC, created_at", ("$id", applicationId))
            .Select(ContactFromRow).Cast<object>().ToList();

    public object SaveContact(JsonObject c, bool reindex = true)
    {
        var id = Str(c, "id");
        if (string.IsNullOrEmpty(id)) id = JsonUtil.Rid("ct");
        var phone = Str(c, "phone");
        if (!string.IsNullOrEmpty(phone)) phone = Contacts.FormatPhone(phone);
        var created = Str(c, "createdAt");
        if (string.IsNullOrEmpty(created)) created = JsonUtil.Now();
        var source = Str(c, "source") == "job posting" ? "job posting" : "you";
        Exec(@"INSERT INTO contacts(id, application_id, name, role, phone, phone_digits, email, source, created_at, updated_at)
               VALUES ($id, $app, $n, $r, $p, $d, $e, $s, $c, $u)
               ON CONFLICT(id) DO UPDATE SET name = excluded.name, role = excluded.role, phone = excluded.phone,
                 phone_digits = excluded.phone_digits, email = excluded.email, updated_at = excluded.updated_at",
            ("$id", id), ("$app", Str(c, "applicationId")), ("$n", Str(c, "name")), ("$r", Str(c, "role")),
            ("$p", phone), ("$d", string.IsNullOrEmpty(phone) ? "" : Contacts.PhoneDigits(phone)),
            ("$e", Str(c, "email")), ("$s", source), ("$c", created), ("$u", JsonUtil.Now()));
        if (reindex) Reindex(Str(c, "applicationId"));
        return ContactFromRow(Query("SELECT * FROM contacts WHERE id = $id", ("$id", id)).First());
    }

    public void DeleteContact(string id)
    {
        var appId = Scalar("SELECT application_id FROM contacts WHERE id = $id", ("$id", id))?.ToString();
        if (appId != null) Tombstone("contact", id);
        Exec("DELETE FROM contacts WHERE id = $id", ("$id", id));
        if (appId != null) Reindex(appId);
    }

    public object UpsertDocument(JsonObject input)
    {
        var jobKey = Str(input, "jobKey");
        var kind = Str(input, "kind");
        var version = input["version"].AsInt(1);
        var id = $"{jobKey}|{kind}|v{version}";
        var prev = Query("SELECT json, sent_at FROM documents WHERE id = $id", ("$id", id)).FirstOrDefault();
        if (prev != null && prev["sent_at"] != null && prev["json"]?.ToString() != Str(input, "json"))
        {
            var max = Convert.ToInt32(Scalar("SELECT MAX(version) FROM documents WHERE job_key = $k AND kind = $kind",
                ("$k", jobKey), ("$kind", kind)) ?? version);
            version = max + 1;
            id = $"{jobKey}|{kind}|v{version}";
        }
        var appId = input["applicationId"].AsString()
                    ?? Scalar("SELECT id FROM applications WHERE job_key = $k ORDER BY updated_at DESC LIMIT 1", ("$k", jobKey))?.ToString();
        var t = JsonUtil.Now();
        Exec(@"INSERT INTO documents(id, application_id, job_key, kind, version, format, file_path, json, engine, model, sent_at, created_at, updated_at)
               VALUES ($id, $app, $jk, $kind, $ver, $fmt, $fp, $json, $eng, $model, NULL, $t, $t)
               ON CONFLICT(id) DO UPDATE SET application_id = COALESCE(excluded.application_id, documents.application_id),
                 format = COALESCE(excluded.format, documents.format), file_path = COALESCE(excluded.file_path, documents.file_path),
                 json = excluded.json, engine = COALESCE(excluded.engine, documents.engine), model = COALESCE(excluded.model, documents.model),
                 updated_at = excluded.updated_at",
            ("$id", id), ("$app", (object?)appId ?? DBNull.Value), ("$jk", jobKey), ("$kind", kind), ("$ver", version),
            ("$fmt", NullIfEmpty(input["format"]?.ToString())), ("$fp", NullIfEmpty(input["filePath"]?.ToString())),
            ("$json", Str(input, "json")), ("$eng", NullIfEmpty(input["engine"]?.ToString())),
            ("$model", NullIfEmpty(input["model"]?.ToString())), ("$t", t));
        return GetDocument(id)!;
    }

    public object? GetDocument(string id)
    {
        var row = Query("SELECT * FROM documents WHERE id = $id", ("$id", id)).FirstOrDefault();
        return row is null ? null : DocFromRow(row);
    }

    public List<object> ListDocuments(JsonObject? filter)
    {
        var applicationId = filter?["applicationId"].AsString();
        var jobKey = filter?["jobKey"].AsString();
        if (!string.IsNullOrEmpty(applicationId))
        {
            var jk = Scalar("SELECT job_key FROM applications WHERE id = $id", ("$id", applicationId))?.ToString() ?? "";
            return Query("SELECT * FROM documents WHERE application_id = $a OR job_key = $k ORDER BY kind, version DESC",
                ("$a", applicationId), ("$k", jk)).Select(DocFromRow).Cast<object>().ToList();
        }
        if (!string.IsNullOrEmpty(jobKey))
            return Query("SELECT * FROM documents WHERE job_key = $k ORDER BY kind, version DESC", ("$k", jobKey))
                .Select(DocFromRow).Cast<object>().ToList();
        return Query("SELECT * FROM documents ORDER BY updated_at DESC LIMIT 200").Select(DocFromRow).Cast<object>().ToList();
    }

    public void MarkSent(string applicationId, string jobKey, JsonObject? versions)
    {
        var t = JsonUtil.Now();
        foreach (var kind in new[] { "resume", "cover_letter" })
        {
            if (versions != null && versions.ContainsKey(kind) && versions[kind] is null) continue;
            Dictionary<string, object?>? row;
            if (versions?[kind] is JsonValue v && v.TryGetValue<int>(out var ver))
                row = Query("SELECT id FROM documents WHERE job_key = $k AND kind = $kind AND version = $v ORDER BY updated_at DESC LIMIT 1",
                    ("$k", jobKey), ("$kind", kind), ("$v", ver)).FirstOrDefault();
            else
                row = Query("SELECT id FROM documents WHERE job_key = $k AND kind = $kind ORDER BY version DESC LIMIT 1",
                    ("$k", jobKey), ("$kind", kind)).FirstOrDefault();
            if (row != null)
                Exec("UPDATE documents SET sent_at = $t, application_id = $a WHERE id = $id",
                    ("$t", t), ("$a", applicationId), ("$id", row["id"]?.ToString()));
        }
    }

    public void AddUsage(JsonObject u)
    {
        Exec(@"INSERT INTO usage(job_key, application_id, task, model, input_tokens, cache_read, cache_write, output_tokens, at, gid)
               VALUES ($jk, $app, $task, $model, $i, $cr, $cw, $o, $at, $gid)",
            ("$jk", NullIfEmpty(u["jobKey"]?.ToString())), ("$app", NullIfEmpty(u["applicationId"]?.ToString())),
            ("$task", Str(u, "task")), ("$model", Str(u, "model")),
            ("$i", (long)(u["inputTokens"].AsNumber() ?? 0)), ("$cr", (long)(u["cacheReadTokens"].AsNumber() ?? 0)),
            ("$cw", (long)(u["cacheWriteTokens"].AsNumber() ?? 0)), ("$o", (long)(u["outputTokens"].AsNumber() ?? 0)),
            ("$at", JsonUtil.Now()), ("$gid", $"{DeviceId}:{Guid.NewGuid()}"));
    }

    public object UsageSummary(JsonObject? filter)
    {
        var where = new List<string>();
        var args = new List<(string, object?)>();
        var jobKey = filter?["jobKey"].AsString();
        var since = filter?["sinceIso"].AsString();
        if (!string.IsNullOrEmpty(jobKey)) { where.Add("job_key = $jk"); args.Add(("$jk", jobKey)); }
        if (!string.IsNullOrEmpty(since)) { where.Add("at >= $s"); args.Add(("$s", since)); }
        var sql = "SELECT COUNT(*) AS calls, COALESCE(SUM(input_tokens),0) AS i, COALESCE(SUM(cache_read),0) AS cr, COALESCE(SUM(cache_write),0) AS cw, COALESCE(SUM(output_tokens),0) AS o FROM usage"
                  + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "");
        var row = Query(sql, args.ToArray()).First();
        return new
        {
            calls = Convert.ToInt32(row["calls"]),
            inputTokens = Convert.ToInt64(row["i"]),
            cacheReadTokens = Convert.ToInt64(row["cr"]),
            cacheWriteTokens = Convert.ToInt64(row["cw"]),
            outputTokens = Convert.ToInt64(row["o"]),
        };
    }

    public bool IsKnownFile(string path)
    {
        if (Scalar("SELECT 1 FROM documents WHERE file_path = $p LIMIT 1", ("$p", path)) != null) return true;
        foreach (var row in Query("SELECT data FROM applications"))
        {
            var rec = JsonUtil.ParseNode(row["data"]?.ToString() ?? "{}") as JsonObject;
            if (rec?["files"] is not JsonArray files) continue;
            foreach (var f in files)
            {
                if (f?["absolutePath"].AsString() == path) return true;
            }
        }
        return false;
    }

    public List<object> Search(string q, int limit = 50)
    {
        var query = q.Trim();
        var hits = new Dictionary<string, Hit>();
        void Add(string id, double score, string on, string? snippet = null)
        {
            if (!hits.TryGetValue(id, out var h)) hits[id] = h = new Hit();
            h.Score += score;
            if (!h.MatchedOn.Contains(on)) h.MatchedOn.Add(on);
            h.Snippet ??= snippet;
        }

        if (query.Length == 0)
        {
            return Query("SELECT id FROM applications ORDER BY COALESCE(date_applied, date_prepared) DESC LIMIT $n", ("$n", limit))
                .Select(r => HitObject(r["id"]?.ToString() ?? "", [], null))
                .Where(h => h != null).Cast<object>().ToList();
        }

        var digits = Contacts.Digits(query);
        if (digits.Length >= 4 && digits.Length >= query.Count(c => !char.IsWhiteSpace(c)) * 0.6)
        {
            var d = digits.Length > 10 ? digits[^10..] : digits;
            foreach (var r in Query("SELECT application_id FROM contacts WHERE phone_digits LIKE $d", ("$d", $"%{d}%")))
                Add(r["application_id"]?.ToString() ?? "", 100, "phone");
        }
        if (query.Contains('@'))
        {
            foreach (var r in Query("SELECT application_id FROM contacts WHERE email LIKE $e", ("$e", $"%{query.ToLowerInvariant()}%")))
                Add(r["application_id"]?.ToString() ?? "", 90, "email");
        }
        foreach (var r in Query("SELECT id FROM applications WHERE company LIKE $q COLLATE NOCASE", ("$q", $"%{query}%")))
            Add(r["id"]?.ToString() ?? "", 40, "company");
        foreach (var r in Query("SELECT id FROM applications WHERE title LIKE $q COLLATE NOCASE", ("$q", $"%{query}%")))
            Add(r["id"]?.ToString() ?? "", 15, "title");
        foreach (var r in Query("SELECT application_id FROM contacts WHERE name LIKE $q COLLATE NOCASE", ("$q", $"%{query}%")))
            Add(r["application_id"]?.ToString() ?? "", 60, "contact");

        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => new string(t.Where(ch => !"\"*^():".Contains(ch)).ToArray()).Trim())
            .Where(t => t.Length > 1).ToList();
        if (terms.Count > 0)
        {
            var fts = string.Join(" AND ", terms.Select(t => $"\"{t}\"*"));
            try
            {
                foreach (var r in Query(
                             @"SELECT application_id, bm25(search, 0, 8, 4, 6, 1) AS rank, snippet(search, 4, '[', ']', '…', 14) AS snip
                               FROM search WHERE search MATCH $q ORDER BY rank LIMIT $n",
                             ("$q", fts), ("$n", limit)))
                {
                    var snip = r["snip"]?.ToString();
                    Add(r["application_id"]?.ToString() ?? "", Math.Max(1, 20 - Convert.ToDouble(r["rank"] ?? 0d)), "text",
                        string.IsNullOrEmpty(snip) ? null : snip);
                }
            }
            catch
            {
            }
        }

        return hits.OrderByDescending(kv => kv.Value.Score).Take(limit)
            .Select(kv => HitObject(kv.Key, kv.Value.MatchedOn, kv.Value.Snippet))
            .Where(h => h != null).Cast<object>().ToList();
    }

    public void ReindexAll()
    {
        Tx(() =>
        {
            Exec("DELETE FROM search");
            foreach (var r in Query("SELECT id FROM applications")) Reindex(r["id"]?.ToString() ?? "");
            return 0;
        });
    }

    public void Reindex(string applicationId)
    {
        Exec("DELETE FROM search WHERE application_id = $id", ("$id", applicationId));
        var rec = GetApplicationObject(applicationId);
        if (rec is null) return;
        var session = GetSessionObject(Str(rec, "jobKey"));
        var contacts = Query("SELECT * FROM contacts WHERE application_id = $id", ("$id", applicationId));
        var people = string.Join(" ; ", contacts.Select(c =>
            string.Join(" ", new[] { c["name"]?.ToString(), c["role"]?.ToString(), c["email"]?.ToString(), c["phone"]?.ToString(),
                string.IsNullOrEmpty(c["phone"]?.ToString()) ? "" : Contacts.PhoneDigits(c["phone"]!.ToString()!) }
                .Where(s => !string.IsNullOrEmpty(s)))));
        var notes = rec["notes"] is JsonArray na
            ? string.Join("\n", na.Select(n => n?["text"].AsString() ?? ""))
            : "";
        var techs = rec["technologies"] is JsonArray ta ? string.Join(", ", ta.Select(x => x?.ToString())) : "";
        var keys = rec["keywords"] is JsonArray ka ? string.Join(", ", ka.Select(x => x?.ToString())) : "";
        var resume = session?["resume"] as JsonObject;
        var body = string.Join("\n", new[]
        {
            Str(rec, "location"),
            rec["salary"]?.ToString() ?? "",
            techs, keys, notes, Str(rec, "jobUrl"),
            session?["job"]?["description"].AsString() ?? "",
            resume is null ? "" : $"{resume["headline"]}\n{resume["summary"]}",
        });
        Exec("INSERT INTO search(application_id, company, title, people, body) VALUES ($id, $c, $t, $p, $b)",
            ("$id", applicationId), ("$c", Str(rec, "company")), ("$t", Str(rec, "title")), ("$p", people), ("$b", body));
    }

    public List<Dictionary<string, object?>> Query(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            using var reader = cmd.ExecuteReader();
            var rows = new List<Dictionary<string, object?>>();
            while (reader.Read())
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < reader.FieldCount; i++)
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }
    }

    public object? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            var v = cmd.ExecuteScalar();
            return v is DBNull ? null : v;
        }
    }

    public void Exec(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    private T Tx<T>(Func<T> fn)
    {
        lock (_gate)
        {
            Exec("BEGIN");
            try
            {
                var result = fn();
                Exec("COMMIT");
                return result;
            }
            catch
            {
                try { Exec("ROLLBACK"); } catch { }
                throw;
            }
        }
    }

    private void Migrate()
    {
        Exec(@"
      CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT);
      CREATE TABLE IF NOT EXISTS kv (key TEXT PRIMARY KEY, value TEXT NOT NULL);
      CREATE TABLE IF NOT EXISTS resumes (
        id TEXT PRIMARY KEY, name TEXT, is_default INTEGER NOT NULL DEFAULT 0,
        data TEXT NOT NULL, source_data BLOB, created_at TEXT, updated_at TEXT);
      CREATE TABLE IF NOT EXISTS profile (id TEXT PRIMARY KEY, data TEXT NOT NULL);
      CREATE TABLE IF NOT EXISTS sessions (job_key TEXT PRIMARY KEY, data TEXT NOT NULL, updated_at TEXT);
      CREATE TABLE IF NOT EXISTS company_research (job_key TEXT PRIMARY KEY, data TEXT NOT NULL, updated_at TEXT);
      CREATE TABLE IF NOT EXISTS applications (
        id TEXT PRIMARY KEY, job_key TEXT, company TEXT, title TEXT, location TEXT, stage TEXT,
        job_url TEXT, date_prepared TEXT, date_applied TEXT, follow_up_date TEXT,
        data TEXT NOT NULL, updated_at TEXT);
      CREATE INDEX IF NOT EXISTS applications_job_key ON applications(job_key);
      CREATE INDEX IF NOT EXISTS applications_company ON applications(company COLLATE NOCASE);
      CREATE TABLE IF NOT EXISTS documents (
        id TEXT PRIMARY KEY, application_id TEXT, job_key TEXT NOT NULL, kind TEXT NOT NULL,
        version INTEGER NOT NULL, format TEXT, file_path TEXT, json TEXT NOT NULL,
        engine TEXT, model TEXT, sent_at TEXT, created_at TEXT, updated_at TEXT);
      CREATE INDEX IF NOT EXISTS documents_job ON documents(job_key);
      CREATE INDEX IF NOT EXISTS documents_app ON documents(application_id);
      CREATE TABLE IF NOT EXISTS contacts (
        id TEXT PRIMARY KEY, application_id TEXT NOT NULL, name TEXT, role TEXT, phone TEXT,
        phone_digits TEXT, email TEXT, source TEXT, created_at TEXT);
      CREATE INDEX IF NOT EXISTS contacts_app ON contacts(application_id);
      CREATE INDEX IF NOT EXISTS contacts_phone ON contacts(phone_digits);
      CREATE TABLE IF NOT EXISTS usage (
        id INTEGER PRIMARY KEY AUTOINCREMENT, job_key TEXT, application_id TEXT, task TEXT, model TEXT,
        input_tokens INTEGER, cache_read INTEGER, cache_write INTEGER, output_tokens INTEGER, at TEXT);
      CREATE TABLE IF NOT EXISTS site_credentials (
        host TEXT PRIMARY KEY, url TEXT NOT NULL, email TEXT NOT NULL, password TEXT NOT NULL, updated_at TEXT NOT NULL);
      CREATE VIRTUAL TABLE IF NOT EXISTS search USING fts5(
        application_id UNINDEXED, company, title, people, body,
        tokenize = 'unicode61 remove_diacritics 2');
      CREATE TABLE IF NOT EXISTS sync_tombstones (
        entity TEXT NOT NULL, id TEXT NOT NULL, match_key TEXT, deleted_at TEXT NOT NULL,
        PRIMARY KEY (entity, id));
      CREATE INDEX IF NOT EXISTS sync_tombstones_key ON sync_tombstones(entity, match_key);
      CREATE TABLE IF NOT EXISTS sync_aliases (
        entity TEXT NOT NULL, from_id TEXT NOT NULL, to_id TEXT NOT NULL, created_at TEXT,
        PRIMARY KEY (entity, from_id));
      CREATE TABLE IF NOT EXISTS sync_log (
        id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, kind TEXT NOT NULL, ok INTEGER NOT NULL,
        file TEXT, peer TEXT, summary TEXT, log_path TEXT, error TEXT);
      CREATE TABLE IF NOT EXISTS auto_apply_jobs (
        job_key TEXT PRIMARY KEY, job_id TEXT, url TEXT NOT NULL, title TEXT, company TEXT,
        status TEXT NOT NULL, reason TEXT, source TEXT, created_at TEXT, updated_at TEXT);
    ");
        AddColumn("applications", "sync_clock", "TEXT");
        AddColumn("applications", "synced_at", "TEXT");
        AddColumn("contacts", "updated_at", "TEXT");
        AddColumn("usage", "gid", "TEXT");
        Exec("UPDATE contacts SET updated_at = COALESCE(created_at, '') WHERE updated_at IS NULL;");
        Exec("CREATE UNIQUE INDEX IF NOT EXISTS usage_gid ON usage(gid);");
        if (Scalar("SELECT value FROM meta WHERE key = 'device_id'") is null)
            Exec("INSERT INTO meta(key, value) VALUES ('device_id', $v)", ("$v", Guid.NewGuid().ToString()));
        Exec("UPDATE usage SET gid = $d || ':' || id WHERE gid IS NULL", ("$d", DeviceId));
        ApplyMind.Schema.Ensure(this);
        AddColumn("applymind_records", "control", "TEXT NOT NULL DEFAULT 'text'");
        Exec(@"UPDATE applymind_records SET control = CASE
            WHEN question_type = 'dropdown' THEN 'combobox'
            WHEN question_type IN ('yes_no', 'multiple_choice', 'availability_authorization') THEN 'radio'
            WHEN question_type = 'long_form' THEN 'textarea'
            WHEN options_json IS NOT NULL AND options_json <> '' AND options_json <> '[]' THEN 'combobox'
            ELSE control END
            WHERE deleted_at IS NULL AND (control IS NULL OR control = '' OR control = 'text')
              AND (question_type IN ('dropdown', 'yes_no', 'multiple_choice', 'long_form', 'availability_authorization')
                   OR (options_json IS NOT NULL AND options_json <> '' AND options_json <> '[]'))");
        ApplyMind.Schema.SeedCatalogWordings(this);
        Exec("INSERT OR REPLACE INTO meta(key, value) VALUES ('schema', $v)", ("$v", SchemaVersion.ToString()));
    }

    private void AddColumn(string table, string column, string type)
    {
        var cols = Query($"PRAGMA table_info({table})");
        if (!cols.Any(c => string.Equals(c["name"]?.ToString(), column, StringComparison.OrdinalIgnoreCase)))
            Exec($"ALTER TABLE {table} ADD COLUMN {column} {type}");
    }

    private void Tombstone(string entity, string id, string? matchKey = null) =>
        Exec(@"INSERT INTO sync_tombstones(entity, id, match_key, deleted_at) VALUES ($e, $id, $m, $t)
               ON CONFLICT(entity, id) DO UPDATE SET match_key = COALESCE(excluded.match_key, sync_tombstones.match_key), deleted_at = excluded.deleted_at",
            ("$e", entity), ("$id", id), ("$m", matchKey), ("$t", JsonUtil.Now()));

    private void Untombstone(string entity, string id) =>
        Exec("DELETE FROM sync_tombstones WHERE entity = $e AND id = $id", ("$e", entity), ("$id", id));

    private void PutApplication(JsonObject rec)
    {
        rec = NormalizeApplication(rec);
        var prevRow = Query("SELECT data, sync_clock FROM applications WHERE id = $id", ("$id", Str(rec, "id"))).FirstOrDefault();
        var prevRaw = prevRow?["data"]?.ToString();
        var prev = prevRaw is null ? null : JsonUtil.ParseNode(prevRaw) as JsonObject;
        var clock = Sync.Clock.StampChanges(Sync.Clock.Parse(prevRow?["sync_clock"]?.ToString()), prev, rec, Str(rec, "updatedAt")).ToJson();
        Exec(@"INSERT INTO applications(id, job_key, company, title, location, stage, job_url, date_prepared, date_applied, follow_up_date, data, updated_at, sync_clock)
               VALUES ($id, $jk, $c, $t, $l, $s, $u, $dp, $da, $fu, $data, $up, $clock)
               ON CONFLICT(id) DO UPDATE SET job_key = excluded.job_key, company = excluded.company, title = excluded.title,
                 location = excluded.location, stage = excluded.stage, job_url = excluded.job_url, date_prepared = excluded.date_prepared,
                 date_applied = excluded.date_applied, follow_up_date = excluded.follow_up_date, data = excluded.data, updated_at = excluded.updated_at,
                 sync_clock = excluded.sync_clock",
            ("$id", Str(rec, "id")), ("$jk", Str(rec, "jobKey")), ("$c", Str(rec, "company")), ("$t", Str(rec, "title")),
            ("$l", Str(rec, "location")), ("$s", Str(rec, "stage")), ("$u", Str(rec, "jobUrl")),
            ("$dp", Str(rec, "datePrepared")), ("$da", NullIfEmpty(rec["dateApplied"]?.ToString())),
            ("$fu", NullIfEmpty(rec["followUpDate"]?.ToString())), ("$data", rec.ToJson()),
            ("$up", Str(rec, "updatedAt")), ("$clock", clock));
        Untombstone("application", Str(rec, "id"));
        Exec("UPDATE documents SET application_id = $id WHERE job_key = $jk AND application_id IS NULL",
            ("$id", Str(rec, "id")), ("$jk", Str(rec, "jobKey")));
    }

    private void AddPostingContacts(JsonObject rec)
    {
        var marker = $"contacts.fromPosting.{Str(rec, "id")}";
        if (KvGet(marker) != null) return;
        var session = GetSessionObject(Str(rec, "jobKey"));
        var text = session?["job"]?["description"].AsString() ?? "";
        if (string.IsNullOrEmpty(text)) return;
        KvSet(marker, true);
        var found = Contacts.Extract(text);
        var existing = Query("SELECT phone, email FROM contacts WHERE application_id = $id", ("$id", Str(rec, "id")));
        foreach (var p in found.Phones)
        {
            if (existing.Any(c => !string.IsNullOrEmpty(c["phone"]?.ToString()) && Contacts.PhoneDigits(c["phone"]!.ToString()!) == Contacts.PhoneDigits(p)))
                continue;
            SaveContact(new JsonObject
            {
                ["id"] = JsonUtil.Rid("ct"),
                ["applicationId"] = Str(rec, "id"),
                ["name"] = "",
                ["role"] = "From the job posting",
                ["phone"] = p,
                ["email"] = "",
                ["source"] = "job posting",
                ["createdAt"] = JsonUtil.Now(),
            }, false);
        }
        foreach (var e in found.Emails)
        {
            if (existing.Any(c => string.Equals(c["email"]?.ToString(), e, StringComparison.OrdinalIgnoreCase))) continue;
            SaveContact(new JsonObject
            {
                ["id"] = JsonUtil.Rid("ct"),
                ["applicationId"] = Str(rec, "id"),
                ["name"] = "",
                ["role"] = "From the job posting",
                ["phone"] = "",
                ["email"] = e,
                ["source"] = "job posting",
                ["createdAt"] = JsonUtil.Now(),
            }, false);
        }
    }

    public static JsonObject NormalizeApplication(JsonObject r)
    {
        var t = JsonUtil.Now();
        r["jobKey"] ??= $"import:{Str(r, "id")}";
        foreach (var key in new[] { "jobId", "salary", "matchScore", "tailoredScore", "resumeFileName", "coverLetterFileName", "dateApplied", "followUpDate", "folderPath" })
            if (!r.ContainsKey(key)) r[key] = null;
        foreach (var key in new[] { "jobUrl", "title", "company", "location" }) r[key] ??= "";
        foreach (var key in new[] { "technologies", "keywords", "missingQualifications", "notes", "files", "stageHistory" })
            if (r[key] is not JsonArray) r[key] = new JsonArray();
        r["remoteStatus"] ??= "unknown";
        r["resumeVersion"] ??= 0;
        r["coverLetterVersion"] ??= 0;
        r["datePrepared"] ??= r["createdAt"]?.DeepClone() ?? t;
        r["createdAt"] ??= t;
        r["updatedAt"] ??= t;
        return r;
    }

    private object? ResumeFromRow(Dictionary<string, object?> r)
    {
        var data = JsonUtil.ParseNode(r["data"]?.ToString() ?? "{}") as JsonObject ?? new JsonObject();
        data["isDefault"] = Convert.ToInt32(r["is_default"] ?? 0) == 1;
        if (r["source_data"] is byte[] blob && blob.Length > 0)
            data["sourceData"] = new JsonObject { ["__afBytes"] = Convert.ToBase64String(blob) };
        else
            data["sourceData"] = null;
        return JsonUtil.ToPlain(data);
    }

    private static object CredFromRow(Dictionary<string, object?> r) => new
    {
        host = r["host"]?.ToString() ?? "",
        url = r["url"]?.ToString() ?? "",
        email = r["email"]?.ToString() ?? "",
        password = r["password"]?.ToString() ?? "",
        updatedAt = r["updated_at"]?.ToString() ?? "",
    };

    private static object ContactFromRow(Dictionary<string, object?> r) => new
    {
        id = r["id"]?.ToString() ?? "",
        applicationId = r["application_id"]?.ToString() ?? "",
        name = r["name"]?.ToString() ?? "",
        role = r["role"]?.ToString() ?? "",
        phone = r["phone"]?.ToString() ?? "",
        email = r["email"]?.ToString() ?? "",
        source = r["source"]?.ToString() == "job posting" ? "job posting" : "you",
        createdAt = r["created_at"]?.ToString() ?? "",
    };

    private static object DocFromRow(Dictionary<string, object?> r) => new
    {
        id = r["id"]?.ToString() ?? "",
        applicationId = r["application_id"]?.ToString(),
        jobKey = r["job_key"]?.ToString() ?? "",
        kind = r["kind"]?.ToString() ?? "",
        version = Convert.ToInt32(r["version"] ?? 0),
        format = r["format"]?.ToString(),
        filePath = r["file_path"]?.ToString(),
        json = r["json"]?.ToString() ?? "",
        engine = r["engine"]?.ToString(),
        model = r["model"]?.ToString(),
        sentAt = r["sent_at"]?.ToString(),
        createdAt = r["created_at"]?.ToString() ?? "",
        updatedAt = r["updated_at"]?.ToString() ?? "",
    };

    private object? HitObject(string id, List<string> matchedOn, string? snippet)
    {
        var application = GetApplication(id);
        if (application is null) return null;
        return new { application, matchedOn, snippet, contacts = ListContacts(id) };
    }

    public static byte[]? DecodeBytes(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonObject obj && obj["__afBytes"] is JsonValue v)
            return Convert.FromBase64String(v.GetValue<string>());
        if (node is JsonArray arr)
        {
            var bytes = new byte[arr.Count];
            for (var i = 0; i < arr.Count; i++) bytes[i] = (byte)(arr[i]?.GetValue<int>() ?? 0);
            return bytes;
        }
        return null;
    }

    private static string Str(JsonObject o, string key) => o[key]?.ToString() ?? "";
    private static object NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? DBNull.Value : s;

    private sealed class Hit
    {
        public double Score;
        public List<string> MatchedOn { get; } = [];
        public string? Snippet;
    }
}
