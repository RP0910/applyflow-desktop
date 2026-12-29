using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using ApplyFlow.Desktop.ApplyMind;
using ApplyFlow.Desktop.AutoApply;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Chat;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.DeepSeek;
using ApplyFlow.Desktop.Data;

namespace ApplyFlow.Desktop.Host;

internal sealed class IpcRouter(MainWindow win, Func<Store> store, ApplyMind.Service mind, Sync.Service sync, JobsBrowser browser, GptHub gpts, GptPool gptPool, AutoApply.Runner autoApply, CvPrompt cvPrompt)
{
    private ClaudeChat claude => gpts.PrimaryClaude;
    private DeepSeekChat deepseek => gpts.PrimaryDeepSeek;
    private const string Openable = @"\.(pdf|docx?|txt|md|json|csv)$";
    private const string FallbackSyncError = "ApplyMind could not store that answer. Your Screening Q&A answer was saved.";
    private readonly HashSet<string> _pickedFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _syncFiles = new(StringComparer.OrdinalIgnoreCase);

    private Store Db => store();

    public async Task<object?> Invoke(string method, JsonArray args)
    {
        JsonNode? A(int i) => i < args.Count ? args[i] : null;
        string S(int i) => A(i).AsString() ?? "";
        int N(int i) => A(i).AsInt();
        JsonObject O(int i) => A(i) as JsonObject ?? new JsonObject();
        JsonArray L(int i) => A(i) as JsonArray ?? [];

        switch (method)
        {
            case "kv.get":
                if (string.Equals(S(0), CvPrompt.SettingsKey, StringComparison.Ordinal)) return cvPrompt.PublicRecord();
                return Db.KvGet(S(0));
            case "kv.set":
                if (string.Equals(S(0), CvPrompt.SettingsKey, StringComparison.Ordinal))
                    throw new InvalidOperationException("The CV prompt can only be changed from the password-protected CV prompt tab.");
                SetValue(S(0), A(1));
                return null;
            case "kv.remove":
                if (string.Equals(S(0), CvPrompt.SettingsKey, StringComparison.Ordinal))
                    throw new InvalidOperationException("The CV prompt can only be changed from the password-protected CV prompt tab.");
                Db.KvRemove(S(0));
                return null;
            case "secret.get": return GetSecret();
            case "secret.set": SetSecret(S(0)); return null;
            case "secret.remove": Db.KvRemove(Paths.SecretKey); return null;

            case "resumes.list": return Db.ListResumes();
            case "resumes.get": return Db.GetResume(S(0));
            case "resumes.save": return Db.SaveResume(O(0));
            case "resumes.setDefault": Db.SetDefaultResume(S(0)); return null;
            case "resumes.delete": Db.DeleteResume(S(0)); return null;
            case "profile.get": return Db.GetProfile();
            case "profile.save": return await SaveProfileAsync(O(0));

            case "applymind.status": return await Task.Run(mind.Status);
            case "applymind.proposals": return await Task.Run(mind.Proposals);
            case "applymind.exact": return await Task.Run(() => mind.Exact(O(0)));
            case "applymind.answerUnknown": return await AnswerUnknownAsync(O(0));
            case "applymind.findAndTrain": return await Task.Run(() => mind.FindAndTrain(O(0)["fields"] as JsonArray ?? [], O(0)["context"] as JsonObject));
            case "applymind.findResumeReady": return await Task.Run(mind.FindAndTrainResumeReady);
            case "applymind.accept": return await Task.Run(() => mind.AcceptFills(L(0)));
            case "applymind.reviews": return await Task.Run(mind.Reviews);
            case "applymind.resolve": await Task.Run(() => mind.Resolve(O(0)["id"].AsString() ?? "", O(0)["action"].AsString() ?? "", O(0)["answer"].AsString())); return null;
            case "applymind.blocked": return await Task.Run(mind.Blocked);
            case "applymind.fillContext": return await Task.Run(mind.FillContext);
            case "applymind.learnPage": return await Task.Run(() => mind.LearnPage(O(0)["items"] as JsonArray ?? [], O(0)["learnDemographics"].AsBool() == true));
            case "applymind.learnSuccessful": return await Task.Run(() => mind.LearnSuccessfulApplication(O(0)["fields"] as JsonArray ?? O(0)["items"] as JsonArray ?? []));
            case "applymind.learnResumeReady": return await Task.Run(mind.LearnFromResumeReadyApplications);
            case "applymind.train": return await Task.Run(mind.TrainNow);
            case "applymind.decideFact": await Task.Run(() => mind.DecideFact(O(0))); return null;
            case "applymind.approveWordings": await Task.Run(() => mind.ApproveWordings(L(0))); return null;
            case "applymind.undoLearn": await Task.Run(() => mind.UndoLearn(L(0))); return null;

            case "siteCredentials.list": return Db.ListSiteCredentials().Select(DecryptCredential).ToList();
            case "siteCredentials.get": return Db.GetSiteCredential(S(0)) is { } found ? DecryptCredential(found) : null;
            case "siteCredentials.save": return DecryptCredential(Db.SaveSiteCredential(EncryptCredential(O(0))));
            case "siteCredentials.delete": Db.DeleteSiteCredential(S(0)); return null;
            case "sessions.get": return Db.GetSession(S(0));
            case "sessions.save":
            {
                var saved = Db.SaveSession(O(0));
                var jobKey = O(0)["jobKey"].AsString() ?? "";
                if (jobKey.Length > 0) _ = Task.Run(() => mind.LearnFromResumeReadyJob(jobKey));
                return saved;
            }
            case "sessions.latest": return Db.LatestSession(A(0).AsNumber() ?? 0);
            case "sessions.delete": Db.DeleteSession(S(0)); return null;
            case "companyResearch.get": return Db.GetCompanyResearch(S(0));
            case "companyResearch.save": return Db.SaveCompanyResearch(O(0)["jobKey"].AsString() ?? "", O(0)["research"] ?? new JsonObject());
            case "applications.list": return Db.ListApplications();
            case "applications.get": return Db.GetApplication(S(0));
            case "applications.byJobKey": return Db.ApplicationsByJobKey(S(0));
            case "applications.save":
            {
                var saved = Db.SaveApplication(O(0));
                autoApply.NoteApplication(O(0));
                var stage = O(0)["stage"].AsString() ?? "";
                var jobKey = O(0)["jobKey"].AsString() ?? "";
                if (stage is "Resume Ready" or "Ready to Apply" && jobKey.Length > 0)
                    _ = Task.Run(() => mind.LearnFromResumeReadyJob(jobKey));
                else if (!string.IsNullOrWhiteSpace(O(0)["submittedAt"].AsString()))
                    _ = Task.Run(mind.TrainNow);
                return saved;
            }
            case "applications.delete": Db.DeleteApplication(S(0)); return null;
            case "applications.import": return Db.ImportApplications(L(0));
            case "search.query": return Db.Search(S(0), A(1).AsInt(50));
            case "documents.upsert": return Db.UpsertDocument(O(0));
            case "documents.list": return Db.ListDocuments(O(0));
            case "documents.get": return Db.GetDocument(S(0));
            case "documents.markSent": Db.MarkSent(S(0), S(1), A(2) as JsonObject); return null;
            case "contacts.list": return Db.ListContacts(S(0));
            case "contacts.save": return Db.SaveContact(O(0));
            case "contacts.delete": Db.DeleteContact(S(0)); return null;
            case "usage.add": Db.AddUsage(O(0)); return null;
            case "usage.summary": return Db.UsageSummary(O(0));

            case "files.write": return WriteFile(O(0));
            case "files.read": return AllowedFile(S(0)) && File.Exists(S(0)) ? Bytes(S(0)) : null;
            case "files.exists": return AllowedFile(S(0)) && Path.Exists(S(0));
            case "files.show": return ShowFile(S(0));
            case "files.open": return OpenFile(S(0));
            case "files.saveAs": return SaveAs(O(0));
            case "files.pickOpen": return PickOpen(O(0));
            case "files.pickFolder": return PickFolder();
            case "files.baseDir": return BaseDir();

            case "dice.send": return await browser.SendAsync(O(0));
            case "dice.setBounds": win.SetBrowserBounds(O(0)); return null;
            case "dice.setVisible": win.SetBrowserVisible(A(0).AsBool() ?? true); return null;
            case "dice.navigate": browser.NavigateJobs(S(0)); return null;
            case "dice.back": await browser.BackAsync(); return null;
            case "dice.backToSearch": await browser.BackToSearchAsync(); return null;
            case "dice.forward": browser.Forward(); return null;
            case "dice.reload": browser.ReloadJobs(); return null;
            case "dice.state": return browser.BrowserState();
            case "dice.clearSession": await browser.ResetSessionAsync(Paths.DiceHome); return null;
            case "browser.state": return browser.TabsState();
            case "browser.newTab": return browser.OpenTab(A(0).AsString());
            case "browser.closeTab": browser.CloseTab(N(0)); return null;
            case "browser.activate": browser.Activate(N(0)); return null;
            case "browser.navigate": browser.NavigateTab(N(0), S(1)); return null;
            case "browser.back": browser.TabBack(N(0)); return null;
            case "browser.forward": browser.TabForward(N(0)); return null;
            case "browser.reload": browser.TabReload(N(0)); return null;
            case "browser.stop": browser.TabStop(N(0)); return null;
            case "browser.retryCheck": browser.RetryCheck(N(0)); return null;
            case "browser.openExternal": return browser.OpenExternally(N(0));
            case "browser.resetSession": await browser.ResetSessionAsync(Paths.JobrightHome); return null;
            case "browser.diagnostics": return await browser.DiagnosticsAsync(await claude.ReportAsync());

            case "reminders.set": SetReminder(O(0)["applicationId"].AsString() ?? "", O(0)); return null;
            case "reminders.clear": SetReminder(S(0), null); return null;

            case "sync.export": return await ExportAsync(O(0)["password"].AsString());
            case "sync.pickImport": return PickImport();
            case "sync.inspect": return await InspectAsync(O(0)["path"].AsString() ?? "", O(0)["password"].AsString());
            case "sync.apply": return await Task.Run(() => sync.Apply(O(0)["token"].AsString() ?? "", O(0)["applySettings"].AsBool() == true));
            case "sync.discard": sync.Discard(S(0)); return null;
            case "sync.history": return await Task.Run(sync.History);
            case "sync.backups": return await Task.Run(sync.ListBackups);
            case "sync.backupNow": return await Task.Run(sync.BackupNow);
            case "sync.restore": return await Task.Run(() => sync.Restore(S(0)));
            case "sync.restoreApplyMind": return await Task.Run(sync.RestoreApplyMind);

            case "app.info": return new { version = Paths.Version, dataDir = Paths.DataDir, dbPath = Db.Path, platform = "win32" };
            case "app.openExternal":
                if (Navigation.IsWeb(S(0))) Shell.Open(S(0));
                return null;
            case "snapshots.save": return SaveSnapshot(O(0));

            case "claudeChat.status": return claude.Status;
            case "claudeChat.open": claude.OpenLogin(); return null;
            case "claudeChat.signOut": await claude.SignOutAsync(); return null;
            case "claudeChat.cancel":
                if (gptPool.UsePool) gptPool.Cancel(S(0));
                else claude.Cancel(S(0));
                return null;
            case "claudeChat.complete": return await FinishChat(WithCvPrompt(O(0)), req => gptPool.CompleteOrAsync(req, () => claude.CompleteAsync(req)));

            case "deepseekChat.status": return deepseek.Status;
            case "deepseekChat.open": deepseek.OpenLogin(); return null;
            case "deepseekChat.signOut": await deepseek.SignOutAsync(); return null;
            case "deepseekChat.cancel":
                if (gptPool.UsePool) gptPool.Cancel(S(0));
                else deepseek.Cancel(S(0));
                return null;
            case "deepseekChat.complete": return await FinishChat(WithCvPrompt(O(0)), req => gptPool.UsePool ? gptPool.CompleteAsync(req) : gptPool.CompleteDeepSeekAsync(req, deepseek.CompleteAsync));

            case "gptPool.status": return gptPool.Snapshot();
            case "gptPool.save": return gptPool.Save(O(0));
            case "gptPool.open": gptPool.Open(S(0)); return null;
            case "gptPool.signOut": await gptPool.SignOutAsync(S(0)); return gptPool.Snapshot();
            case "gptPool.addAccount": return gpts.AddAccount(S(0));
            case "gptPool.removeAccount": return await gpts.RemoveAccountAsync(S(0));
            case "gptPool.complete": return await FinishChat(WithCvPrompt(O(0)), gptPool.CompleteAsync);

            case "cvPrompt.status": return cvPrompt.Snapshot();
            case "cvPrompt.setPassword": return cvPrompt.SetPassword(O(0));
            case "cvPrompt.changePassword": return cvPrompt.ChangePassword(O(0));
            case "cvPrompt.unlock": return cvPrompt.Unlock(S(0));
            case "cvPrompt.lock": return cvPrompt.Lock();
            case "cvPrompt.reveal": return cvPrompt.Reveal(S(0));
            case "cvPrompt.revealBuiltin": return cvPrompt.RevealBuiltin(S(0));
            case "cvPrompt.save": return cvPrompt.Save(O(0));
            case "cvPrompt.clear": return cvPrompt.Clear(S(0));
            case "cvPrompt.download": return cvPrompt.Download(S(0));
            case "gptPool.cancel": gptPool.Cancel(S(0)); return null;

            case "autoApply.status": return autoApply.Status();
            case "autoApply.start": autoApply.Start(); return autoApply.Status();
            case "autoApply.startResumeReady": return autoApply.StartResumeReady();
            case "autoApply.stop": autoApply.Stop(); return autoApply.Status();
            case "autoApply.paused": return autoApply.PausedJobs();
            case "autoApply.jobs": return autoApply.Jobs();
            case "autoApply.retryPaused": return autoApply.RetryPaused(A(0).AsString());
            default: throw new InvalidOperationException($"Unknown method {method}");
        }
    }


    private JsonObject WithCvPrompt(JsonObject req)
    {
        cvPrompt.ApplyChat(req);
        return req;
    }

    private async Task<object> AnswerUnknownAsync(JsonObject req)
    {
        var fields = req["fields"] as JsonArray ?? [];
        var jobKey = req["jobKey"].AsString();
        var questions = new JsonArray();
        var pending = new List<JsonObject>();
        var filled = new JsonArray();
        foreach (var node in fields.OfType<JsonObject>())
        {
            var label = (node["label"].AsString() ?? node["question"].AsString() ?? "").Trim();
            var control = node["control"].AsString() ?? "text";
            if (label.Length == 0 || control == "file") continue;
            var sensitive = node["sensitive"].AsString() ?? "";
            if ((sensitive == "legal_consent" || FormScrape.IsLegal(label, Strings(node["options"]), node["context"].AsString()))
                && !FormScrape.IsPrivacyConsent(label, node["context"].AsString())) continue;
            var query = new JsonObject
            {
                ["question"] = label,
                ["control"] = control,
                ["options"] = node["options"]?.DeepClone() ?? new JsonArray(),
                ["sensitive"] = sensitive,
                ["fieldContext"] = node["context"].AsString() ?? "",
                ["jobKey"] = jobKey,
            };
            var exact = await Task.Run(() => mind.Exact(query));
            if (!string.IsNullOrWhiteSpace(exact))
            {
                filled.Add(new JsonObject { ["question"] = label, ["answer"] = exact });
                continue;
            }
            pending.Add(node);
            questions.Add(new JsonObject
            {
                ["fieldId"] = node["fieldId"].AsString() ?? "",
                ["question"] = label,
                ["control"] = control,
                ["required"] = node["required"].AsBool() == true,
                ["context"] = node["context"].AsString() ?? "",
                ["options"] = node["options"]?.DeepClone() ?? new JsonArray(),
            });
        }
        if (pending.Count == 0) return Array.Empty<object>();

        var context = mind.GptContext(jobKey, filled);
        var jobTitle = context["job"]?["title"].AsString() ?? "this job";
        var company = context["job"]?["company"].AsString() ?? "";
        var chat = new JsonObject
        {
            ["requestId"] = JsonUtil.Rid("aq"),
            ["title"] = string.IsNullOrWhiteSpace(company) ? $"Apply — {jobTitle}" : $"Apply — {company} {jobTitle}",
            ["prompt"] = GptAsk.Prompt(context, questions),
            ["timeoutMs"] = 120_000,
        };
        var result = gptPool.UsePool
            ? await gptPool.CompleteAsync(chat)
            : await gpts.PrimaryClaude.CompleteAsync(chat);
        if (!result.Ok || string.IsNullOrWhiteSpace(result.Text)) return Array.Empty<object>();
        var answers = GptAsk.Parse(result.Text);
        if (answers.Count == 0) return Array.Empty<object>();

        var output = new List<object>();
        foreach (var field in pending)
        {
            var label = (field["label"].AsString() ?? field["question"].AsString() ?? "").Trim();
            var fieldId = field["fieldId"].AsString() ?? "";
            var recommended = fieldId.Length > 0 && answers.TryGetValue("id:" + fieldId, out var byId) ? byId : GptAsk.MatchQuestion(answers, label);
            if (string.IsNullOrWhiteSpace(recommended)) continue;
            var query = new JsonObject
            {
                ["question"] = label,
                ["control"] = field["control"].AsString() ?? "text",
                ["options"] = field["options"]?.DeepClone() ?? new JsonArray(),
                ["sensitive"] = field["sensitive"].AsString() ?? "",
                ["fieldContext"] = field["context"].AsString() ?? "",
                ["jobKey"] = jobKey,
            };
            var history = (field["context"].AsString() ?? "").Contains("Work Experience", StringComparison.OrdinalIgnoreCase);
            var fixedAnswer = mind.UsesKnownApplicationAnswer(query);
            var fitted = history || fixedAnswer ? mind.Exact(query) : mind.FitMappedAnswer(query, recommended);
            if ((history || fixedAnswer) && string.IsNullOrWhiteSpace(fitted)) fitted = mind.FitMappedAnswer(query, recommended);
            var control = field["control"].AsString() ?? "text";
            var choice = control is "combobox" or "select" or "checkbox" or "radio";
            if (!history && !fixedAnswer && string.IsNullOrWhiteSpace(fitted) && !choice && Strings(field["options"]).Length == 0)
                fitted = recommended.Trim();
            if (string.IsNullOrWhiteSpace(fitted)) continue;
            output.Add(new { fieldId = field["fieldId"].AsString() ?? "", question = label, answer = fitted });
        }
        return output;
    }

    private static string[] Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(item => item.AsString() ?? "").Where(text => text.Length > 0).ToArray()
            : [];

    private static async Task<ChatResult> FinishChat(JsonObject req, Func<JsonObject, Task<ChatResult>> run) =>
        ResumeJson.Normalize(await run(req), req);

    private void SetValue(string key, JsonNode? value)
    {
        if (key == Paths.SettingsKey && value is JsonObject next && next["saveLocation"].AsString() is { Length: > 0 } chosen)
        {
            var before = SavedFolder() ?? "";
            var testRun = Paths.IsDevelopment && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPLYFLOW_USER_DATA"));
            if (chosen != before && !_pickedFolders.Contains(chosen) && !testRun) next["saveLocation"] = before;
        }
        Db.KvSet(key, value);
    }

    private async Task<object> SaveProfileAsync(JsonObject profile)
    {
        var saved = Db.SaveProfile(profile);
        string? syncError = null;
        try
        {
            await Task.Run(() => mind.SyncFromProfile(Db.GetProfileObject(), ProfileSync.Correct, () => sync.BackupFor("before-applymind").Path));
        }
        catch (Exception e)
        {
            syncError = string.IsNullOrWhiteSpace(e.Message) ? FallbackSyncError : e.Message;
            win.Emit("applymind:sync-error", new { message = syncError });
        }
        return new { profile = saved, syncError };
    }

    private void SetReminder(string applicationId, JsonObject? reminder)
    {
        var all = Db.KvGetNode(Paths.RemindersKey) as JsonObject ?? new JsonObject();
        if (reminder is null) all.Remove(applicationId);
        else all[applicationId] = new JsonObject { ["whenIso"] = reminder["whenIso"].AsString(), ["label"] = reminder["label"].AsString() };
        Db.KvSet(Paths.RemindersKey, all);
    }


    private string? SavedFolder() => (Db.KvGetNode(Paths.SettingsKey) as JsonObject)?["saveLocation"].AsString();

    public string BaseDir() => SavedFolder() is { Length: > 0 } chosen && Path.IsPathFullyQualified(chosen) ? chosen : Paths.DocumentsDir();

    private bool AllowedFile(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var target = Path.GetFullPath(path);
        return IsInside(Path.Combine(BaseDir(), "ApplyFlow"), target) || IsInside(Paths.DataDir, target) || _syncFiles.Contains(target) || Db.IsKnownFile(path);
    }

    private static bool IsInside(string dir, string target)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(dir), target);
        return relative == "." || (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    private object WriteFile(JsonObject file)
    {
        var folder = BaseDir();
        var target = Path.GetFullPath(Path.Combine(folder, (file["relativePath"].AsString() ?? "").TrimStart('/', '\\')));
        if (!IsInside(folder, target)) throw new InvalidOperationException("Refusing to write outside the save folder.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (file["conflict"].AsString() == "uniquify") target = UniquePath(target);
        File.WriteAllBytes(target, Store.DecodeBytes(file["bytes"]) ?? []);
        return new { absolutePath = target };
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var extension = Path.GetExtension(path);
        var stem = path[..^extension.Length];
        for (var i = 1; i < 1000; i++)
            if (!File.Exists($"{stem} ({i}){extension}")) return $"{stem} ({i}){extension}";
        return $"{stem}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{extension}";
    }

    private static JsonObject Bytes(string path) => new() { ["__afBytes"] = Convert.ToBase64String(File.ReadAllBytes(path)) };

    private bool ShowFile(string path)
    {
        if (!AllowedFile(path) || !Path.Exists(path)) return false;
        Shell.ShowInFolder(Path.GetFullPath(path));
        return true;
    }

    private string OpenFile(string path)
    {
        if (!AllowedFile(path) || !Path.Exists(path)) return "That file is not available.";
        if (!Directory.Exists(path) && !Regex.IsMatch(path, Openable, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return "ApplyFlow only opens documents.";
        return Shell.Open(path);
    }

    private string SaveSnapshot(JsonObject snapshot)
    {
        var dir = Path.Combine(Paths.DataDir, "page-snapshots");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"snapshot-{JsonUtil.Now().Replace(':', '-').Replace('.', '-')}.html");
        var unopened = string.Join(" | ", (snapshot["unopened"] as JsonArray ?? []).Select(x => Start(x.AsString() ?? "", 160)));
        File.WriteAllText(file, $"<!-- unopened: {(unopened.Length == 0 ? "none" : unopened)} -->\n{Start(snapshot["html"].AsString() ?? "", 8_000_000)}");
        return file;
    }

    private static string Start(string text, int length) => text.Length <= length ? text : text[..length];


    private string? SaveAs(JsonObject file)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = file["defaultName"].AsString() ?? "document",
            InitialDirectory = BaseDir(),
            Filter = DialogFilter(file["filters"] as JsonArray),
        };
        if (dialog.ShowDialog(win) != true) return null;
        File.WriteAllBytes(dialog.FileName, Store.DecodeBytes(file["bytes"]) ?? []);
        return dialog.FileName;
    }

    private object? PickOpen(JsonObject request)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = DialogFilter(request["filters"] as JsonArray) };
        return dialog.ShowDialog(win) == true ? new { name = Path.GetFileName(dialog.FileName), bytes = Bytes(dialog.FileName) } : null;
    }

    private string? PickFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = BaseDir() };
        if (dialog.ShowDialog(win) != true) return null;
        _pickedFolders.Add(dialog.FolderName);
        return dialog.FolderName;
    }

    private async Task<object?> ExportAsync(string? password)
    {
        const string extension = "." + Sync.Service.Extension;
        var device = Regex.Replace(Environment.MachineName, @"[^A-Za-z0-9_-]+", "-");
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export all ApplyFlow data",
            FileName = $"ApplyFlow-{device}-{JsonUtil.Now()[..10]}{extension}",
            Filter = $"ApplyFlow data|*{extension}",
            InitialDirectory = Paths.DocumentsDir(),
        };
        if (dialog.ShowDialog(win) != true) return null;
        var target = dialog.FileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? dialog.FileName : dialog.FileName + extension;
        var result = await Task.Run(() => sync.ExportTo(target, NullIfEmpty(password)));
        _syncFiles.Add(Path.GetFullPath(target));
        return result;
    }

    private string? PickImport()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Import ApplyFlow data", Filter = $"ApplyFlow data|*.{Sync.Service.Extension}|All files|*.*" };
        if (dialog.ShowDialog(win) != true) return null;
        _syncFiles.Add(Path.GetFullPath(dialog.FileName));
        return dialog.FileName;
    }

    private Task<object> InspectAsync(string path, string? password) =>
        path.Length > 0 && _syncFiles.Contains(Path.GetFullPath(path))
            ? Task.Run(() => sync.Inspect(path, NullIfEmpty(password)))
            : throw new InvalidOperationException("Choose the file again.");

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static string DialogFilter(JsonArray? filters)
    {
        var parts = (filters ?? []).OfType<JsonObject>().Select(f =>
        {
            var extensions = (f["extensions"] as JsonArray ?? []).Select(e => "*." + e.AsString()).ToList();
            return $"{f["name"].AsString() ?? "Files"}|{(extensions.Count == 0 ? "*.*" : string.Join(";", extensions))}";
        }).ToList();
        return parts.Count == 0 ? "All files|*.*" : string.Join("|", parts);
    }


    private string? GetSecret()
    {
        if (Db.KvGetNode(Paths.SecretKey) is not JsonObject saved) return null;
        try { return Decode(saved["v"].AsString() ?? "", saved["enc"].AsBool() == true); }
        catch (Exception) { return null; }
    }

    private void SetSecret(string value)
    {
        var (text, encrypted) = Encode(value);
        Db.KvSet(Paths.SecretKey, new JsonObject { ["v"] = text, ["enc"] = encrypted });
    }

    private static JsonObject EncryptCredential(JsonObject credential)
    {
        var copy = credential.DeepClone().AsObject();
        var (text, encrypted) = Encode(copy["password"].AsString() ?? "");
        copy["password"] = $"enc:{(encrypted ? 1 : 0)}:{text}";
        return copy;
    }

    private static object DecryptCredential(object credential)
    {
        var node = JsonUtil.ParseNode(JsonUtil.Stringify(credential))!.AsObject();
        var stored = Regex.Match(node["password"].AsString() ?? "", "^enc:([01]):(.*)$");
        if (stored.Success)
        {
            try { node["password"] = Decode(stored.Groups[2].Value, stored.Groups[1].Value == "1"); }
            catch (Exception) { }
        }
        return node;
    }

    private static (string Text, bool Encrypted) Encode(string plain) =>
        SafeStorage.Available ? (SafeStorage.EncryptString(plain), true) : (Convert.ToBase64String(Encoding.UTF8.GetBytes(plain)), false);

    private static string Decode(string text, bool encrypted) =>
        encrypted ? SafeStorage.DecryptString(text) : Encoding.UTF8.GetString(Convert.FromBase64String(text));
}
