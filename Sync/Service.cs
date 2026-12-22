using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;
using Microsoft.Data.Sqlite;

namespace ApplyFlow.Desktop.Sync;

/// <summary>
/// Export, import, backups and restore. These can take a while (hashing files, compressing, deriving a key), so the window
/// runs them on a background thread and shows the progress they report.
/// </summary>
internal sealed class Service
{
    public const string Extension = "applyflow";
    private const long MaxFileBytes = 256L * 1024 * 1024;
    private static readonly Regex Restorable = new(@"\.(pdf|docx?|txt|md|json|csv|rtf|odt|html?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const int AutoBackupsKept = 15;
    private const string LastExportMeta = "sync.lastExportAt";

    private readonly Func<Store> _store;
    private readonly Action<Store> _replace;
    private readonly string _userDataDir;
    private readonly Func<string> _baseDir;
    private readonly ApplyMind.Service _applyMind;
    private readonly Action<object> _progress;
    private readonly Action? _afterCommit;
    private Pending? _pending;
    private int _busy;

    public Service(Func<Store> store, Action<Store> replace, string userDataDir, Func<string> baseDir, ApplyMind.Service applyMind, Action<object> progress, Action? afterCommit = null)
    {
        _store = store;
        _replace = replace;
        _userDataDir = userDataDir;
        _baseDir = baseDir;
        _applyMind = applyMind;
        _progress = progress;
        _afterCommit = afterCommit;
    }

    public string BackupsDir => Path.Combine(_userDataDir, "backups");
    public string LogsDir => Path.Combine(_userDataDir, "sync-logs");

    public object ExportTo(string target, string? password)
    {
        return Exclusive(() =>
        {
            var log = new OpLog("export");
            try
            {
                Progress("export", "Reading the database");
                var store = _store();
                var (snapshot, blobs) = Local.ReadLocal(store);
                log.Add($"Device {snapshot["deviceId"]}; {(snapshot["applications"] as JsonArray)?.Count ?? 0} applications, {(snapshot["documents"] as JsonArray)?.Count ?? 0} documents, {(snapshot["contacts"] as JsonArray)?.Count ?? 0} contacts.");

                var paths = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in Arr(snapshot["applications"]))
                    foreach (var f in (a["record"]?["files"] as JsonArray ?? []).OfType<JsonObject>())
                        if (!string.IsNullOrEmpty(f["absolutePath"]?.ToString()))
                            paths[f["absolutePath"]!.ToString()] = f["relativePath"]?.ToString();
                foreach (var d in Arr(snapshot["documents"]))
                    if (!string.IsNullOrEmpty(d["filePath"]?.ToString()) && !paths.ContainsKey(d["filePath"]!.ToString()))
                        paths[d["filePath"]!.ToString()] = null;

                var files = new Dictionary<string, byte[]>(blobs);
                var refs = new Dictionary<string, (string Sha, string Rel)>(StringComparer.OrdinalIgnoreCase);
                var missing = 0;
                var i = 0;
                foreach (var (abs, hint) in paths)
                {
                    Progress("export", "Collecting documents", ++i, paths.Count);
                    var hashed = HashIfFile(abs);
                    if (hashed is null)
                    {
                        missing++;
                        log.Add($"Missing or unreadable, not included: {abs}");
                        continue;
                    }
                    files[hashed.Value.Sha] = hashed.Value.Bytes;
                    refs[abs] = (hashed.Value.Sha, RelativeFor(abs, hint));
                }

                var data = snapshot.DeepClone()!.AsObject();
                var apps = new JsonArray();
                foreach (var a in Arr(data["applications"]))
                {
                    var rec = (a["record"] as JsonObject)!.DeepClone()!.AsObject();
                    var nextFiles = new JsonArray();
                    foreach (var f in (rec["files"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        var item = f.DeepClone()!.AsObject();
                        var abs = item["absolutePath"]?.ToString();
                        item["absolutePath"] = null;
                        item["sha256"] = abs != null && refs.TryGetValue(abs, out var r) ? r.Sha : null;
                        nextFiles.Add(item);
                    }
                    rec["files"] = nextFiles;
                    apps.Add(new JsonObject { ["record"] = rec, ["clock"] = a["clock"]?.DeepClone(), ["syncedAt"] = null });
                }
                data["applications"] = apps;
                var docs = new JsonArray();
                foreach (var d in Arr(data["documents"]))
                {
                    var row = d.DeepClone()!.AsObject();
                    var abs = row["filePath"]?.ToString();
                    row["filePath"] = null;
                    if (abs != null && refs.TryGetValue(abs, out var r))
                    {
                        row["fileSha256"] = r.Sha;
                        row["fileRelativePath"] = r.Rel;
                    }
                    else
                    {
                        row["fileSha256"] = null;
                        row["fileRelativePath"] = null;
                    }
                    docs.Add(row);
                }
                data["documents"] = docs;
                data["kv"] = Local.ExportableKv(data["kv"] as JsonObject ?? new JsonObject());

                var counts = new JsonObject
                {
                    ["applications"] = (data["applications"] as JsonArray)?.Count ?? 0,
                    ["contacts"] = (data["contacts"] as JsonArray)?.Count ?? 0,
                    ["documents"] = (data["documents"] as JsonArray)?.Count ?? 0,
                    ["sessions"] = (data["sessions"] as JsonArray)?.Count ?? 0,
                    ["resumes"] = (data["resumes"] as JsonArray)?.Count ?? 0,
                    ["usage"] = (data["usage"] as JsonArray)?.Count ?? 0,
                    ["deletions"] = (data["tombstones"] as JsonArray)?.Count ?? 0,
                };
                var exportedAt = JsonUtil.Now();
                _applyMind.HoldFillerRecords(() => BackupInternal("before-applymind").Path);
                var settings = store.KvGetNode(Paths.SettingsKey) as JsonObject;
                bool? autoFill = settings?["autoFillSavedAnswers"].AsBool();
                var mind = _applyMind.ExportSection(Paths.Version, autoFill);
                var applymind = new
                {
                    verified = Arr(mind["records"]).Count(r => r["deletedAt"] is null && r["status"]?.ToString() == "verified"),
                    accepted = Arr(mind["records"]).Count(r => r["deletedAt"] is null && r["status"]?.ToString() == "accepted"),
                    patterns = Arr(mind["records"]).Where(r => r["deletedAt"] is null).Select(r => r["patternId"]?.ToString()).Distinct().Count(),
                    history = (mind["history"] as JsonArray)?.Count ?? 0,
                };
                var manifest = new JsonObject
                {
                    ["format"] = Archive.FormatId,
                    ["formatVersion"] = Archive.FormatVersion,
                    ["appVersion"] = Paths.Version,
                    ["schemaVersion"] = Store.SchemaVersion,
                    ["exportedAt"] = exportedAt,
                    ["device"] = new JsonObject { ["id"] = store.DeviceId, ["name"] = Environment.MachineName, ["platform"] = "win32" },
                    ["counts"] = counts,
                };
                Progress("export", "Compressing");
                var bytes = Archive.WriteBundle(manifest, data, files, password, mind);
                if (bytes.Length > Archive.MaxArchiveBytes) throw new InvalidOperationException("The export is larger than ApplyFlow can import on another computer.");
                Progress("export", "Checking the file");
                var check = Archive.ReadBundle(bytes, password);
                if ((check.Data["applications"] as JsonArray)?.Count != counts["applications"]!.GetValue<int>() || check.Files.Count != files.Count)
                    throw new InvalidOperationException("The export did not pass its own check. Nothing was saved.");
                Progress("export", "Saving");
                var part = target + ".part";
                File.WriteAllBytes(part, bytes);
                File.Move(part, target, overwrite: true);
                store.MetaSet(LastExportMeta, exportedAt);
                log.Add($"Wrote {bytes.Length} bytes with {files.Count} files ({missing} missing) to {target}{(string.IsNullOrEmpty(password) ? "" : " (password protected)")}.");
                var logPath = WriteLog(log);
                var summary = $"{counts["applications"]} applications, {files.Count} files{(missing > 0 ? $", {missing} missing files skipped" : "")}{(string.IsNullOrEmpty(password) ? "" : ", password protected")}";
                Record("export", true, target, null, summary, logPath, null);
                return new
                {
                    path = target,
                    bytes = bytes.Length,
                    counts = JsonUtil.ToPlain(counts),
                    files = files.Count,
                    missingFiles = missing,
                    encrypted = !string.IsNullOrEmpty(password),
                    applymind,
                };
            }
            catch (Exception ex)
            {
                log.Add($"FAILED: {ex.Message}");
                try { File.Delete(target + ".part"); } catch { /* ignore */ }
                Record("export", false, target, null, "Export failed", WriteLog(log), ex.Message);
                throw new InvalidOperationException($"Export failed: {ex.Message}");
            }
            finally
            {
                Progress("export", "Done", 1, 1);
            }
        });
    }

    public object Inspect(string path, string? password)
    {
        return Exclusive<object>(() =>
        {
            _pending = null;
            try
            {
                Progress("inspect", "Reading the file");
                var info = new FileInfo(path);
                if (info.Length > Archive.MaxArchiveBytes) return new { status = "error", path, message = "The file is larger than ApplyFlow can import." };
                var buf = File.ReadAllBytes(path);
                if (!Archive.IsApplyFlowArchive(buf)) return new { status = "error", path, message = "This is not an ApplyFlow data file." };
                var encrypted = Archive.IsEncrypted(buf);
                if (encrypted && string.IsNullOrEmpty(password)) return new { status = "password-required", path };
                Progress("inspect", encrypted ? "Decrypting and checking" : "Checking");
                var opened = Archive.ReadBundle(buf, password);
                var warnings = new List<string>();
                var incoming = Local.SanitizeSnapshot(opened.Data, warnings);
                JsonObject? applymind = null;
                if (opened.ApplyMind != null)
                {
                    // Checked exactly as it was written, then repaired, because the checksum covers the original text.
                    ApplyMind.Transfer.VerifySection(opened.ApplyMind);
                    applymind = ApplyMind.Transfer.Repair(opened.ApplyMind);
                }
                if (opened.Manifest["schemaVersion"].AsInt() > Store.SchemaVersion)
                    warnings.Add($"The file came from a newer ApplyFlow ({opened.Manifest["appVersion"]}). Data this version does not understand is kept as it is.");
                var pending = new Pending(Guid.NewGuid().ToString("n"), path, opened.Manifest, incoming, opened.Files, warnings, applymind);
                Progress("inspect", "Comparing with this computer");
                var (plan, _, _) = ComputePlan(pending, false);
                _pending = pending;
                var store = _store();
                return new
                {
                    status = "ready",
                    path,
                    token = pending.Token,
                    source = new
                    {
                        deviceId = opened.Manifest["device"]?["id"]?.ToString() ?? "",
                        deviceName = opened.Manifest["device"]?["name"]?.ToString() ?? "Unknown computer",
                        platform = opened.Manifest["device"]?["platform"]?.ToString() ?? "",
                        appVersion = opened.Manifest["appVersion"]?.ToString() ?? "",
                        schemaVersion = opened.Manifest["schemaVersion"].AsInt(),
                        exportedAt = opened.Manifest["exportedAt"]?.ToString() ?? "",
                        encrypted,
                        sameDevice = opened.Manifest["device"]?["id"]?.ToString() == store.DeviceId,
                        counts = JsonUtil.ToPlain(opened.Manifest["counts"] ?? new JsonObject()),
                    },
                    report = JsonUtil.ToPlain(plan.Report),
                    hasSettings = incoming["kv"]?[Paths.SettingsKey] != null,
                };
            }
            catch (ArchiveException ex) when (ex.Code is "password-required" or "bad-password")
            {
                return new { status = "password-required", path, message = ex.Message };
            }
            catch (Exception ex)
            {
                return new { status = "error", path, message = ex.Message };
            }
            finally
            {
                Progress("inspect", "Done", 1, 1);
            }
        });
    }

    public object Apply(string token, bool applySettings)
    {
        return Exclusive(() =>
        {
            var p = _pending;
            if (p is null || p.Token != token) throw new InvalidOperationException("The import preview has expired. Choose the file again.");
            var log = new OpLog("import");
            var peer = $"{p.Manifest["device"]?["name"] ?? "Unknown"} ({Clip(p.Manifest["device"]?["id"].AsString(), 8)})";
            log.Add($"File {p.Path}, exported {p.Manifest["exportedAt"]} by ApplyFlow {p.Manifest["appVersion"]} on {peer}.");
            var written = new List<string>();
            Backup? backup = null;
            try
            {
                Progress("import", "Backing up this computer’s data");
                backup = BackupInternal("before-import");
                log.Add($"Backup: {backup.Path}");
                Progress("import", "Planning the merge");
                var (plan, files, blobs) = ComputePlan(p, applySettings);
                var i = 0;
                foreach (var w in files.Writes)
                {
                    Progress("import", "Restoring documents", ++i, files.Writes.Count);
                    var bytes = p.Files[w.Sha];
                    Directory.CreateDirectory(Path.GetDirectoryName(w.Path)!);
                    var part = w.Path + ".applyflow-part";
                    File.WriteAllBytes(part, bytes);
                    if (File.Exists(w.Path))
                    {
                        try { File.Delete(part); } catch { /* ignore */ }
                        throw new InvalidOperationException($"A file appeared while importing, so it was not overwritten: {w.Path}");
                    }
                    File.Move(part, w.Path);
                    written.Add(w.Path);
                    log.Add($"Restored {w.Path}");
                }
                Progress("import", "Merging records");
                var prepared = p.ApplyMind != null ? _applyMind.PrepareImport(p.ApplyMind) : null;
                if (!plan.IsEmpty || plan.AppsTouched.Count > 0 || plan.Tombstones.Count > 0 || plan.Aliases.Count > 0 || prepared != null)
                {
                    Local.ApplyPlan(_store(), plan, blobs, JsonUtil.Now(), () => prepared?.Write());
                }
                if (prepared != null)
                {
                    var retrained = false;
                    try { prepared.Retrain(); retrained = true; }
                    catch (Exception err) { log.Add($"Warning: ApplyMind retrain failed ({Clip(err.Message, 180)})."); }
                    plan.Report["applymind"] = new JsonObject
                    {
                        ["added"] = prepared.Report.Added,
                        ["merged"] = prepared.Report.Merged,
                        ["skipped"] = prepared.Report.Skipped,
                        ["conflicts"] = prepared.Report.Conflicts,
                        ["retrained"] = retrained,
                    };
                }
                foreach (var c in (plan.Report["conflicts"] as JsonArray ?? []).OfType<JsonObject>())
                    log.Add($"Conflict: {c["label"]}{(c["field"] != null ? $" [{c["field"]}]" : "")}: here “{c["local"] ?? ""}”, other “{c["incoming"] ?? ""}”. {c["resolution"]}");
                foreach (var w in (plan.Report["warnings"] as JsonArray ?? [])) log.Add($"Warning: {w}");
                var summary = Summarize(plan.Report);
                log.Add(summary);
                try { _afterCommit?.Invoke(); }
                catch (Exception err) { log.Add($"Warning: ApplyMind reconcile failed ({Clip(err.Message, 180)})."); }
                var logPath = WriteLog(log);
                Record("import", true, p.Path, peer, summary, logPath, null);
                _pending = null;
                return new { report = JsonUtil.ToPlain(plan.Report), backup = BackupInfo(backup), logPath };
            }
            catch (Exception ex)
            {
                log.Add($"FAILED: {ex.Message}. The database was left unchanged.");
                foreach (var w in written)
                {
                    try { File.Delete(w); } catch { /* ignore */ }
                    log.Add($"Removed {w}");
                }
                var logPath = WriteLog(log);
                Record("import", false, p.Path, peer, "Import failed; nothing was changed", logPath, ex.Message);
                throw new InvalidOperationException($"Import failed and nothing was changed: {ex.Message}{(backup != null ? $" A backup from just before the import is in {backup.Path}." : "")}");
            }
            finally
            {
                Progress("import", "Done", 1, 1);
            }
        });
    }

    public void Discard(string token)
    {
        if (_pending?.Token == token) _pending = null;
    }

    public List<object> History()
    {
        return _store().Query("SELECT * FROM sync_log ORDER BY id DESC LIMIT 100").Select(r => (object)new
        {
            id = Convert.ToInt32(r["id"]),
            at = r["at"]?.ToString(),
            kind = r["kind"]?.ToString(),
            ok = Convert.ToInt32(r["ok"] ?? 0) == 1,
            file = r["file"]?.ToString(),
            peer = r["peer"]?.ToString(),
            summary = r["summary"]?.ToString() ?? "",
            logPath = r["log_path"]?.ToString(),
            error = r["error"]?.ToString(),
        }).ToList();
    }

    public List<object> ListBackups() => ListBackupInfos().Select(BackupInfo).Cast<object>().ToList();

    public object BackupNow() => Exclusive(() =>
    {
        Progress("backup", "Backing up");
        try
        {
            var b = BackupInternal("manual");
            Record("backup", true, b.Path, null, $"Backup {b.Name}", null, null);
            return BackupInfo(b);
        }
        finally { Progress("backup", "Done", 1, 1); }
    });

    public Backup BackupFor(string reason)
    {
        var b = BackupInternal(reason);
        Record("backup", true, b.Path, null, $"Backup {b.Name}", null, null);
        return b;
    }

    public object Restore(string name)
    {
        return Exclusive(() =>
        {
            var source = ListBackupInfos().FirstOrDefault(b => b.Name == Path.GetFileName(name))
                         ?? throw new InvalidOperationException("That backup no longer exists.");
            Progress("restore", "Checking the backup");
            try
            {
                using var check = new SqliteConnection(Store.ConnectionString(source.Path, readOnly: true));
                check.Open();
                using var cmd = check.CreateCommand();
                cmd.CommandText = "PRAGMA integrity_check";
                if (cmd.ExecuteScalar()?.ToString() != "ok") throw new InvalidOperationException("The backup is damaged.");
                cmd.CommandText = "SELECT COUNT(*) FROM applications";
                cmd.ExecuteScalar();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"That backup cannot be restored: {ex.Message}");
            }
            Progress("restore", "Backing up the current data");
            var safety = BackupInternal("before-restore");
            var dbPath = _store().Path;
            Progress("restore", "Restoring");
            _store().Dispose();
            Exception? failure = null;
            try
            {
                var part = dbPath + ".restore-part";
                File.Copy(source.Path, part, true);
                // These must go: SQLite would replay the old journal into the restored database.
                File.Delete(dbPath + "-wal");
                File.Delete(dbPath + "-shm");
                File.Move(part, dbPath, true);
            }
            catch (Exception ex) { failure = ex; }
            _replace(new Store(dbPath));
            Progress("restore", "Done", 1, 1);
            if (failure != null)
            {
                Record("restore", false, source.Path, null, "Restore failed; the data was left as it was", null, failure.Message);
                throw new InvalidOperationException($"Restore failed and your data was left as it was: {failure.Message}");
            }
            Record("restore", true, source.Path, null, $"Restored {source.Name}; the data from before is in {safety.Name}", null, null);
            return new { restored = BackupInfo(source), safetyBackup = BackupInfo(safety) };
        });
    }

    public object RestoreApplyMind()
    {
        return Exclusive(() =>
        {
            var latest = ListBackupInfos().FirstOrDefault() ?? throw new InvalidOperationException("There is no ApplyMind backup to restore.");
            BackupInternal("before-applymind-restore");
            using var src = new SqliteConnection(Store.ConnectionString(latest.Path, readOnly: true));
            src.Open();
            var store = _store();
            var names = new[] { "applymind_patterns", "applymind_records", "applymind_history", "applymind_tombstones", "applymind_proposals", "applymind_facts", "applymind_models", "applymind_reviews" };
            store.InTransaction(() =>
            {
                foreach (var name in names)
                {
                    using var exists = src.CreateCommand();
                    exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n";
                    exists.Parameters.AddWithValue("$n", name);
                    if (exists.ExecuteScalar() is null) continue;
                    store.Exec($"DELETE FROM {name}");
                    using var sel = src.CreateCommand();
                    sel.CommandText = $"SELECT * FROM {name}";
                    using var reader = sel.ExecuteReader();
                    var cols = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                    while (reader.Read())
                    {
                        var args = cols.Select((c, i) => ($"${c}", reader.IsDBNull(i) ? null : reader.GetValue(i))).ToArray();
                        store.Exec($"INSERT INTO {name}({string.Join(", ", cols)}) VALUES ({string.Join(", ", cols.Select(c => "$" + c))})", args);
                    }
                }
                return 0;
            });
            return BackupInfo(latest);
        });
    }

    private (MergePlan Plan, FilePlan Files, Dictionary<string, byte[]> Blobs) ComputePlan(Pending p, bool applySettings)
    {
        var store = _store();
        var (local, _) = Local.ReadLocal(store);
        var report0 = MergePlan.EmptyReport();
        var files = PlanFiles(local, p.Incoming, p.Files, report0);
        var plan = Merge.MergeSnapshots(local, p.Incoming, new MergeOptions
        {
            Now = JsonUtil.Now(),
            FileFor = sha => sha != null && files.Map.TryGetValue(sha, out var path) ? path : null,
            ApplySettings = applySettings,
            LastExportAt = store.MetaGet(LastExportMeta),
        });
        plan.Report["files"] = report0["files"]!.DeepClone();
        foreach (var w in p.Warnings) plan.Report["warnings"]!.AsArray().Add(w);
        foreach (var w in report0["warnings"]!.AsArray()) plan.Report["warnings"]!.AsArray().Add(w?.DeepClone());
        var blobs = new Dictionary<string, byte[]>();
        foreach (var r in Arr(p.Incoming["resumes"]))
        {
            var sha = r["sourceSha256"]?.ToString();
            if (!string.IsNullOrEmpty(sha) && p.Files.TryGetValue(sha, out var bytes)) blobs[sha] = bytes;
        }
        return (plan, files, blobs);
    }

    private FilePlan PlanFiles(JsonObject local, JsonObject incoming, Dictionary<string, byte[]> available, JsonObject report)
    {
        var wanted = new Dictionary<string, string>();
        foreach (var a in Arr(incoming["applications"]))
            foreach (var f in (a["record"]?["files"] as JsonArray ?? []).OfType<JsonObject>())
                if (!string.IsNullOrEmpty(f["sha256"]?.ToString()) && !wanted.ContainsKey(f["sha256"]!.ToString()))
                    wanted[f["sha256"]!.ToString()] = f["relativePath"]?.ToString() ?? "";
        foreach (var d in Arr(incoming["documents"]))
            if (!string.IsNullOrEmpty(d["fileSha256"]?.ToString()) && !wanted.ContainsKey(d["fileSha256"]!.ToString()))
                wanted[d["fileSha256"]!.ToString()] = d["fileRelativePath"]?.ToString() ?? $"ApplyFlow/Imported/{Regex.Replace(d["id"]?.ToString() ?? "file", @"[^\w.-]+", "_")}.{d["format"] ?? "pdf"}";

        var sizes = wanted.Keys.Select(sha => available.TryGetValue(sha, out var b) ? b.Length : (int?)null).Where(n => n != null).Select(n => n!.Value).ToHashSet();
        var localIndex = new Dictionary<string, string>();
        var localPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in Arr(local["applications"]))
            foreach (var f in (a["record"]?["files"] as JsonArray ?? []).OfType<JsonObject>())
                if (!string.IsNullOrEmpty(f["absolutePath"]?.ToString())) localPaths.Add(f["absolutePath"]!.ToString());
        foreach (var d in Arr(local["documents"]))
            if (!string.IsNullOrEmpty(d["filePath"]?.ToString())) localPaths.Add(d["filePath"]!.ToString());
        foreach (var p in localPaths)
        {
            try
            {
                var s = new FileInfo(p);
                if (!s.Exists || !sizes.Contains((int)s.Length)) continue;
            }
            catch { continue; }
            var h = HashIfFile(p);
            if (h != null && !localIndex.ContainsKey(h.Value.Sha)) localIndex[h.Value.Sha] = p;
        }

        var plan = new FilePlan();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sha, rel) in wanted)
        {
            if (!available.ContainsKey(sha))
            {
                IncFiles(report, "missing");
                continue;
            }
            if (localIndex.TryGetValue(sha, out var have))
            {
                plan.Map[sha] = have;
                IncFiles(report, "reused");
                continue;
            }
            var target = SafeTarget(rel);
            if (target is null || !Restorable.IsMatch(target))
            {
                IncFiles(report, "skipped");
                report["warnings"]!.AsArray().Add($"Skipped a file with an unsafe name or type: {Clip(rel, 120)}");
                continue;
            }
            var ext = Path.GetExtension(target);
            var stem = target[..^ext.Length];
            string? chosen = null;
            for (var i = 0; i < 1000 && chosen is null; i++)
            {
                var candidate = i == 0 ? target : $"{stem} ({i}){ext}";
                if (claimed.Contains(candidate)) continue;
                if (!File.Exists(candidate)) { chosen = candidate; break; }
                var h = HashIfFile(candidate);
                if (h?.Sha == sha)
                {
                    plan.Map[sha] = candidate;
                    IncFiles(report, "reused");
                    break;
                }
            }
            if (plan.Map.ContainsKey(sha)) continue;
            if (chosen is null) { IncFiles(report, "skipped"); continue; }
            claimed.Add(chosen);
            plan.Map[sha] = chosen;
            plan.Writes.Add((sha, chosen));
            IncFiles(report, chosen == target ? "added" : "renamed");
        }
        return plan;
    }

    private string? SafeTarget(string rel)
    {
        var clean = rel.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(clean) || clean.StartsWith("..") || Path.IsPathRooted(clean) || Regex.IsMatch(clean, @"(^|/)\.\.(/|$)") || Regex.IsMatch(Regex.Replace(clean, @"^[A-Za-z]:", ""), @"[\0:*?""<>|]"))
            return null;
        var baseDir = Path.GetFullPath(_baseDir());
        var target = Path.GetFullPath(Path.Combine(baseDir, clean.Replace('/', Path.DirectorySeparatorChar)));
        var r = Path.GetRelativePath(baseDir, target);
        if (string.IsNullOrEmpty(r) || r.StartsWith("..") || Path.IsPathRooted(r)) return null;
        return target;
    }

    private string RelativeFor(string abs, string? hint)
    {
        if (!string.IsNullOrEmpty(hint) && SafeTarget(hint) != null) return hint.Replace('\\', '/');
        var r = Path.GetRelativePath(Path.GetFullPath(_baseDir()), Path.GetFullPath(abs));
        if (!string.IsNullOrEmpty(r) && !r.StartsWith("..") && !Path.IsPathRooted(r)) return r.Replace('\\', '/');
        return $"ApplyFlow/Imported/{Path.GetFileName(abs)}";
    }

    private static (string Sha, byte[] Bytes)? HashIfFile(string p)
    {
        try
        {
            var s = new FileInfo(p);
            if (!s.Exists || s.Length > MaxFileBytes) return null;
            var bytes = File.ReadAllBytes(p);
            return (Archive.Sha256(bytes), bytes);
        }
        catch { return null; }
    }

    private Backup BackupInternal(string reason)
    {
        Directory.CreateDirectory(BackupsDir);
        var name = $"applyflow-{Stamp()}-{Regex.Replace(reason, @"[^a-z-]", "")}.sqlite";
        var target = Path.Combine(BackupsDir, name);
        if (File.Exists(target)) File.Delete(target);
        var store = _store();
        store.Exec("PRAGMA wal_checkpoint(FULL);");
        store.Exec($"VACUUM INTO '{target.Replace("'", "''")}'");
        Prune();
        return new Backup(name, target, JsonUtil.Now(), new FileInfo(target).Length, reason);
    }

    private void Prune()
    {
        var auto = ListBackupInfos().Where(b => b.Reason is not "manual" and not "before-applymind").Skip(AutoBackupsKept);
        foreach (var b in auto) try { File.Delete(b.Path); } catch { /* keep going */ }
    }

    private List<Backup> ListBackupInfos()
    {
        if (!Directory.Exists(BackupsDir)) return [];
        var outList = new List<Backup>();
        foreach (var path in Directory.GetFiles(BackupsDir, "*.sqlite"))
        {
            var name = Path.GetFileName(path);
            var m = Regex.Match(name, @"^applyflow-(\d{8}T\d{6}Z)-([a-z-]+)\.sqlite$");
            // Only ApplyFlow's own backups. Other files in this folder must not be listed, restored or removed by Prune.
            if (!m.Success) continue;
            try
            {
                var s = new FileInfo(path);
                var t = m.Groups[1].Value;
                var iso = $"{t[..4]}-{t[4..6]}-{t[6..8]}T{t[9..11]}:{t[11..13]}:{t[13..15]}Z";
                outList.Add(new Backup(name, path, iso, s.Length, m.Groups[2].Value));
            }
            catch { /* skip */ }
        }
        return outList.OrderByDescending(b => b.CreatedAt, StringComparer.Ordinal).ThenByDescending(b => b.Name, StringComparer.Ordinal).ToList();
    }

    private T Exclusive<T>(Func<T> fn)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) throw new InvalidOperationException("Another export, import or restore is still running.");
        try { return fn(); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private void Progress(string op, string step, int done = 0, int total = 0) => _progress(new { op, step, done, total });

    private string? WriteLog(OpLog log)
    {
        try
        {
            Directory.CreateDirectory(LogsDir);
            var p = Path.Combine(LogsDir, $"{Stamp()}-{log.Kind}.txt");
            File.WriteAllText(p, string.Join('\n', log.Lines) + "\n");
            return p;
        }
        catch { return null; }
    }

    private void Record(string kind, bool ok, string? file, string? peer, string summary, string? logPath, string? error)
    {
        try
        {
            _store().Exec("INSERT INTO sync_log(at, kind, ok, file, peer, summary, log_path, error) VALUES ($at, $k, $ok, $f, $p, $s, $l, $e)",
                ("$at", JsonUtil.Now()), ("$k", kind), ("$ok", ok ? 1 : 0), ("$f", file), ("$p", peer), ("$s", summary), ("$l", logPath), ("$e", error));
        }
        catch { /* logging must not fail the operation */ }
    }

    private static string Summarize(JsonObject r)
    {
        var e = r["entities"]!["applications"]!;
        var parts = new List<string> { $"Applications: {e["added"]} new, {e["updated"]} updated, {e["merged"]} merged, {e["deleted"]} deleted, {e["unchanged"]} unchanged" };
        var others = new[] { "contacts", "documents", "sessions", "resumes" }
            .Select(k => (k, n: r["entities"]![k]!["added"].AsInt() + r["entities"]![k]!["updated"].AsInt() + r["entities"]![k]!["merged"].AsInt()))
            .Where(x => x.n > 0)
            .Select(x => $"{x.n} {x.k}")
            .ToList();
        if (others.Count > 0) parts.Add($"also {string.Join(", ", others)} added or updated");
        parts.Add($"files: {r["files"]!["added"]} added, {r["files"]!["reused"]} already here");
        var conflicts = new[] { "applications", "contacts", "documents", "sessions", "companyResearch", "resumes", "profile", "usage" }
            .Sum(k => r["entities"]![k]!["conflicts"].AsInt());
        if (conflicts > 0) parts.Add($"{conflicts} conflict{(conflicts == 1 ? "" : "s")} resolved");
        return string.Join("; ", parts);
    }

    private static string Stamp() => DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
    private static object BackupInfo(Backup b) => new { name = b.Name, path = b.Path, createdAt = b.CreatedAt, bytes = b.Bytes, reason = b.Reason };
    private static string Clip(string? text, int max) => text is null ? "" : text.Length <= max ? text : text[..max];
    private static List<JsonObject> Arr(JsonNode? n) => (n as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
    private static void IncFiles(JsonObject report, string field) =>
        report["files"]![field] = report["files"]![field].AsInt() + 1;

    private sealed class OpLog(string kind)
    {
        public string Kind { get; } = kind;
        public List<string> Lines { get; } = [$"{JsonUtil.Now()}  ApplyFlow {kind}"];
        public void Add(string line) => Lines.Add($"{JsonUtil.Now()}  {line}");
    }

    private sealed class FilePlan
    {
        public Dictionary<string, string> Map { get; } = [];
        public List<(string Sha, string Path)> Writes { get; } = [];
    }

    private sealed record Pending(string Token, string Path, JsonObject Manifest, JsonObject Incoming, Dictionary<string, byte[]> Files, List<string> Warnings, JsonObject? ApplyMind);
    public sealed record Backup(string Name, string Path, string CreatedAt, long Bytes, string Reason);
}
