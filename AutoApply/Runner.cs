using System.Text.Json.Nodes;
using ApplyFlow.Desktop.ApplyMind;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Chat;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.AutoApply;

internal sealed class Runner(
    Queue queue,
    JobsBrowser browser,
    UiDriver ui,
    Service mind,
    GptPool gptPool,
    GptHub gpts,
    Func<Task> ensureReady,
    Action showApply,
    Action<string, object?> emit,
    Action<string, string> notify,
    Func<bool> stopOnProblem)
{
    public const int DailyCap = 25;
    private static readonly TimeSpan BetweenJobs = TimeSpan.FromSeconds(8);
    private CancellationTokenSource? _cancel;
    private Task? _loop;
    private string _label = "Idle";
    private string? _currentKey;
    private string? _gptRequest;
    private string? _gptNote;
    private bool _resumeReadyOnly;
    private readonly Dictionary<string, int> _fillTries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _gptTried = new(StringComparer.OrdinalIgnoreCase);

    public bool Running => _loop is { IsCompleted: false };

    public object Status() => new
    {
        running = Running,
        label = _label,
        currentJobKey = _currentKey,
        source = "jobright",
        dailyCap = DailyCap,
        appliedToday = queue.AppliedToday(),
        onProblem = stopOnProblem() ? "stop" : "continue",
        queue = queue.Snapshot(),
    };

    public object PausedJobs() => queue.List(Queue.Paused);

    public void NoteApplication(JsonObject record)
    {
        var jobKey = record["jobKey"].AsString() ?? "";
        if (jobKey.Length == 0 || !queue.AlreadyApplied(jobKey)) return;
        queue.MarkApplied(jobKey);
        Publish();
    }

    public object Jobs() => queue.Jobs();

    public void Start()
    {
        if (Running) return;
        _resumeReadyOnly = false;
        queue.RecoverInterrupted();
        _cancel = new CancellationTokenSource();
        _loop = RunAsync(_cancel.Token);
        Publish();
    }

    public object StartResumeReady()
    {
        if (Running) return Status();
        _resumeReadyOnly = true;
        queue.RecoverInterrupted();
        var queued = queue.EnqueueResumeReady();
        _cancel = new CancellationTokenSource();
        _loop = RunAsync(_cancel.Token);
        Publish();
        return new { queued, status = Status() };
    }

    public object RetryPaused(string? jobKey = null)
    {
        var retried = queue.RequeuePaused(jobKey);
        if (retried > 0 && !Running) Start();
        else Publish();
        return new { retried, status = Status() };
    }

    public void Stop()
    {
        _cancel?.Cancel();
        if (_gptRequest is { Length: > 0 } request) gptPool.Cancel(request);
        _label = "Stopping…";
        Publish();
    }

    private async Task RunAsync(CancellationToken cancel)
    {
        try
        {
            SetLabel("Opening Jobright…");
            await ensureReady();
            showApply();
            await ReleasePanelAsync(cancel);
            if (_resumeReadyOnly)
            {
                var queued = queue.EnqueueResumeReady();
                SetLabel(queued == 0 ? "No Resume Ready applications to apply." : $"Applying {queued} Resume Ready application(s)…");
            }
            else await CollectAsync(cancel);

            while (!cancel.IsCancellationRequested)
            {
                if (queue.AppliedToday() >= DailyCap)
                {
                    SetLabel($"Daily limit of {DailyCap} applications reached.");
                    notify("Auto Apply paused", $"ApplyFlow reached today's limit of {DailyCap} Jobright applications.");
                    break;
                }

                var job = _resumeReadyOnly ? queue.NextQueuedResumeReady() : queue.NextQueued();
                if (job is null)
                {
                    if (!_resumeReadyOnly) await CollectAsync(cancel);
                    job = _resumeReadyOnly ? queue.NextQueuedResumeReady() : queue.NextQueued();
                    if (job is null)
                    {
                        SetLabel(_resumeReadyOnly
                            ? (queue.Count(Queue.Paused) > 0
                                ? $"Finished Resume Ready applications. {queue.Count(Queue.Paused)} job(s) stay paused for you."
                                : "Finished Resume Ready applications.")
                            : queue.Count(Queue.Paused) > 0
                                ? $"Finished this list. {queue.Count(Queue.Paused)} job(s) stay paused for you."
                                : "Finished this Jobright list.");
                        notify("Auto Apply finished", _label);
                        break;
                    }
                }

                _currentKey = job.JobKey;
                queue.Mark(job.JobKey, Queue.Running, null);
                SetLabel($"Applying to {job.Title} at {job.Company}…");
                try
                {
                    var outcome = await ApplyOneAsync(job, cancel);
                    queue.Mark(job.JobKey, outcome.Status, outcome.Reason);
                    if (outcome.Status != Queue.Applied && outcome.Status != Queue.Skipped)
                    {
                        var paused = queue.Get(job.JobKey) ?? job;
                        var reason = string.IsNullOrWhiteSpace(paused.Company)
                            ? $"{paused.Title}: {outcome.Reason}"
                            : $"{paused.Title} at {paused.Company}: {outcome.Reason}";
                        notify("Job paused", reason);
                        if (stopOnProblem())
                        {
                            SetLabel($"Stopped so you can finish this application. {reason}");
                            notify("Auto Apply stopped", reason);
                            Publish();
                            break;
                        }
                        SetLabel($"Paused this job and continuing. {reason}");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    queue.Mark(job.JobKey, Queue.Paused, e.Message);
                    var reason = $"{job.Title} at {job.Company}: {e.Message}";
                    notify("Job paused", reason);
                    if (stopOnProblem())
                    {
                        SetLabel($"Stopped so you can finish this application. {reason}");
                        notify("Auto Apply stopped", reason);
                        Publish();
                        break;
                    }
                    SetLabel($"Paused this job and continuing. {reason}");
                }

                await ReleasePanelAsync(cancel);
                Publish();
                await Task.Delay(BetweenJobs, cancel);
            }
        }
        catch (OperationCanceledException)
        {
            if (_currentKey is { } key && queue.Get(key)?.Status == Queue.Running)
            {
                if (queue.AlreadyApplied(key)) queue.Mark(key, Queue.Applied, null);
                else queue.Mark(key, Queue.Paused, "Stopped before this job finished.");
            }
            SetLabel(queue.Count(Queue.Paused) > 0
                ? $"Stopped. {queue.Count(Queue.Paused)} job(s) stay paused for you."
                : "Stopped.");
        }
        catch (Exception e)
        {
            SetLabel(e.Message);
            notify("Auto Apply stopped", e.Message);
        }
        finally
        {
            _currentKey = null;
            _cancel?.Dispose();
            _cancel = null;
            Publish();
        }
    }

    private async Task CollectAsync(CancellationToken cancel)
    {
        SetLabel("Reading Jobright jobs…");
        var listUrl = Navigation.IsDiceSearchUrl(browser.JobsUrl) && Navigation.IsOnSite(browser.JobsUrl, "jobright.ai")
            ? browser.JobsUrl
            : Paths.JobrightHome;
        if (!string.Equals(browser.JobsUrl.Split('#')[0], listUrl.Split('#')[0], StringComparison.OrdinalIgnoreCase) || !browser.JobsReady)
        {
            browser.NavigateJobs(listUrl);
            await browser.WaitForJobsAsync(url => Navigation.IsOnSite(url, "jobright.ai") && Navigation.IsDiceSearchUrl(url), cancel);
        }
        else
        {
            await browser.WaitForJobsAsync(url => Navigation.IsOnSite(url, "jobright.ai"), cancel);
        }

        JsonObject? scan = null;
        for (var i = 0; i < 20; i++)
        {
            cancel.ThrowIfCancellationRequested();
            scan = await SendPageAsync("AF_LIST_JOBS");
            if (scan?["ok"].AsBool() == false)
                throw new InvalidOperationException(scan["message"].AsString() ?? "ApplyFlow could not read the Jobright list.");
            if ((scan?["cards"] as JsonArray)?.Count > 0) break;
            await Task.Delay(500, cancel);
        }
        if ((scan?["cards"] as JsonArray)?.Count is null or 0)
            throw new InvalidOperationException("No Jobright jobs were found on this list yet. Open Jobright recommendations and try again.");

        foreach (var card in (scan?["cards"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var method = card["method"].AsString() ?? "";
            var jobId = card["jobId"].AsString();
            var jobKey = card["jobKey"].AsString() ?? (jobId is { Length: > 0 } ? $"jobright:{jobId}" : null);
            var href = card["href"].AsString();
            if (jobKey is null) continue;
            var url = href is { Length: > 0 } ? href : jobId is { Length: > 0 } ? $"https://jobright.ai/jobs/info/{jobId}" : null;
            if (url is null) continue;
            var title = card["title"].AsString() ?? "Jobright job";
            var company = card["company"].AsString() ?? "";

            if (method != "autofill")
            {
                queue.UpsertFound(jobKey, jobId, url, title, company, "jobright");
                if (queue.Get(jobKey) is { Status: Queue.Queued })
                    queue.Mark(jobKey, Queue.Skipped, method == "apply_now" ? "Apply Now is not supported." : "This Jobright job is not Apply with Autofill.");
                continue;
            }

            queue.UpsertFound(jobKey, jobId, url, title, company, "jobright");
        }
        Publish();
    }

    private async Task<(string Status, string? Reason)> ApplyOneAsync(QueueJob job, CancellationToken cancel)
    {
        if (queue.AlreadyApplied(job.JobKey)) return (Queue.Skipped, "Already applied.");
        _fillTries.Clear();
        _gptTried.Clear();
        _gptNote = null;

        browser.NavigateJobs(job.Url);
        await browser.WaitForJobsAsync(url => IsThisJob(url, job), cancel);
        await ReleasePanelAsync(cancel);

        var page = await ReadPageAsync(job, cancel);
        queue.UpdateDetails(job.JobKey, page?["title"].AsString(), page?["company"].AsString());
        job = queue.Get(job.JobKey) ?? job;
        SetLabel(string.IsNullOrWhiteSpace(job.Company)
            ? $"Applying to {job.Title}…"
            : $"Applying to {job.Title} at {job.Company}…");
        if (page?["captchaDetected"].AsBool() == true)
            return (Queue.Paused, "Jobright is showing a security check.");
        if (page?["loginRequired"].AsBool() == true)
            return (Queue.Paused, "Jobright wants you to sign in.");
        if (IsApplyNow(page) || page?["blocker"]?["kind"].AsString() == "apply_now")
            return (Queue.Skipped, "Apply Now is not supported.");
        if (page?["applyMethod"].AsString() is "referral")
            return (Queue.Skipped, "Referral roles are not supported.");
        if (!IsAutofill(page) && page?["pageType"].AsString() == "job-detail")
            return (Queue.Paused, "This Jobright job is not clearly labeled Apply with Autofill.");

        showApply();
        if (!await WaitForStartButtonAsync(cancel))
            return (Queue.Paused, "Tailor & Apply was not ready for this job.");

        var start = await ui.ReadAsync();
        if (start.Label is "Applied" or "Back to search results")
            return (Queue.Skipped, "Already applied.");
        if (start.Label == "Apply again")
            return (Queue.Skipped, "Already applied.");
        if (start.Label is not ("Tailor & Apply" or "Apply now"))
            return (Queue.Paused, string.IsNullOrWhiteSpace(start.Hint) ? $"ApplyFlow stopped at “{start.Label}”." : start.Hint);

        if (!await ui.ClickPrimaryAsync(start.Label))
            return (Queue.Paused, "ApplyFlow could not start Tailor & Apply.");

        var finished = await WaitForApplyEndAsync(cancel);
        if (finished.Status == Queue.Applied)
        {
            await TryMarkJobrightAsync(cancel);
            return finished;
        }
        return finished;
    }

    private async Task<JsonObject?> ReadPageAsync(QueueJob job, CancellationToken cancel)
    {
        JsonObject? last = null;
        for (var i = 0; i < 25; i++)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var page = await SendPageAsync("AF_GET_PAGE_STATE");
                if (page is null) continue;
                last = page;
                var url = page["url"].AsString() ?? browser.JobsUrl;
                if (!IsThisJob(url, job)) { await Task.Delay(400, cancel); continue; }
                if (page["pageType"].AsString() is "application") return page;
                if (page["pageType"].AsString() is "job-detail" && MethodKnown(page)) return page;
            }
            catch (Exception) { }
            await Task.Delay(400, cancel);
        }
        return last;
    }

    private static bool IsThisJob(string url, QueueJob job)
    {
        if (!Navigation.IsOnSite(url, "jobright.ai")) return false;
        if (job.JobId is { Length: > 0 } id && url.Contains(id, StringComparison.OrdinalIgnoreCase)) return true;
        return url.Contains("/jobs/info/", StringComparison.OrdinalIgnoreCase) && job.Url.Contains(url.Split('?')[0], StringComparison.OrdinalIgnoreCase);
    }

    private static bool MethodKnown(JsonObject page) =>
        IsAutofill(page) || IsApplyNow(page) || page["applyMethod"].AsString() is "referral";

    private static bool IsAutofill(JsonObject? page)
    {
        if (page?["applyMethod"].AsString() is "autofill") return true;
        var label = page?["applyMethodLabel"].AsString() ?? "";
        return label.Contains("autofill", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsApplyNow(JsonObject? page)
    {
        if (page?["applyMethod"].AsString() is "apply_now") return true;
        var label = page?["applyMethodLabel"].AsString() ?? "";
        return label.Contains("apply now", StringComparison.OrdinalIgnoreCase) && !label.Contains("autofill", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> WaitForStartButtonAsync(CancellationToken cancel)
    {
        for (var i = 0; i < 40; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var panel = await ui.ReadAsync();
            if (panel.Label is "Return to application" || panel.Secondary == "Close job")
            {
                await ui.ClickButtonAsync("Close job");
                await Task.Delay(400, cancel);
                continue;
            }
            if (!panel.Disabled && panel.Label is "Tailor & Apply" or "Apply now" or "Apply again" or "Applied" or "Back to search results")
                return true;
            await Task.Delay(500, cancel);
        }
        return false;
    }

    private async Task ReleasePanelAsync(CancellationToken cancel)
    {
        for (var i = 0; i < 16; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var panel = await ui.ReadAsync();
            if (panel.Label is "Return to application" || panel.Secondary == "Close job")
            {
                await ui.ClickButtonAsync("Close job");
                await Task.Delay(400, cancel);
                continue;
            }
            if (panel.Label is "" or "Tailor & Apply" or "Apply now" or "Apply again" or "Applied" or "Back to search results")
                return;
            if (panel.Label is "Continue" or "Submit application" or "Done" or "Open employer site")
                return;
            await Task.Delay(300, cancel);
        }
    }

    private async Task<(string Status, string? Reason)> WaitForApplyEndAsync(CancellationToken cancel)
    {
        var started = Environment.TickCount64;
        var submitted = false;
        var submitTries = 0;
        var fillPasses = 0;
        var stallKey = "";
        var workingSince = 0L;
        var remembered = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        while (Environment.TickCount64 - started < 15 * 60_000)
        {
            cancel.ThrowIfCancellationRequested();
            var panel = await ui.ReadAsync();
            if (panel.Label is "Applied" or "Back to search results" || queue.AlreadyApplied(_currentKey ?? ""))
            {
                await RememberFilledAsync(remembered);
                LearnSuccessful(remembered);
                return (Queue.Applied, null);
            }

            if (ApplyStillWorking(panel))
            {
                if (workingSince == 0) workingSince = Environment.TickCount64;
                if (Environment.TickCount64 - workingSince < 90_000)
                {
                    await Task.Delay(700, cancel);
                    continue;
                }
            }
            else workingSince = 0;

            await FindTrainAndFillAsync(remembered, cancel);
            panel = await ui.ReadAsync();

            if (panel.Label == "Submit application")
            {
                if (panel.Disabled)
                {
                    fillPasses++;
                    if (fillPasses < 4)
                    {
                        await Task.Delay(700, cancel);
                        continue;
                    }
                    var leftover = await RemainingRequiredAsync();
                    if (leftover.Legal)
                        return (Queue.Paused, "A legal acknowledgement still needs an answer.");
                    if (leftover.Unmatched.Count > 0)
                        return (Queue.Paused, GptPauseReason(leftover.Unmatched.Count, required: false));
                    return (Queue.Paused, PauseReason(panel));
                }
                if (submitted)
                {
                    submitTries++;
                    if (submitTries >= 4)
                        return (Queue.Paused, "Submit did not finish, so this job was left for you.");
                }
                await RememberFilledAsync(remembered);
                submitted = await ui.ClickPrimaryAsync("Submit application");
                fillPasses = 0;
                stallKey = "";
                await Task.Delay(800, cancel);
                continue;
            }

            if (panel.Label is "Return to application")
            {
                await ReleasePanelAsync(cancel);
                continue;
            }
            if (panel.Label is "Continue" || panel.Label.Contains("question", StringComparison.OrdinalIgnoreCase))
            {
                await FindTrainAndFillAsync(remembered, cancel);
                panel = await ui.ReadAsync();
                if (FormUnreachable(panel))
                {
                    fillPasses = stallKey == "form" ? fillPasses + 1 : 1;
                    stallKey = "form";
                    if (fillPasses < 3)
                    {
                        if (panel.Label is "Continue") await ui.ClickPrimaryAsync("Continue");
                        await Task.Delay(800, cancel);
                        continue;
                    }
                    return (Queue.Paused, PauseReason(panel));
                }
                var leftover = await RemainingRequiredAsync();
                if (leftover.Legal)
                    return (Queue.Paused, "A legal acknowledgement still needs an answer.");
                if (leftover.Unmatched.Count > 0)
                {
                    var key = string.Join("|", leftover.Unmatched);
                    fillPasses = key == stallKey ? fillPasses + 1 : 1;
                    stallKey = key;
                    if (fillPasses < 3)
                    {
                        await Task.Delay(700, cancel);
                        continue;
                    }
                    return (Queue.Paused, GptPauseReason(leftover.Unmatched.Count, required: true));
                }
                if (panel.Label is "Continue" || (await ui.ReadAsync()).Label is "Continue")
                    await ui.ClickPrimaryAsync("Continue");
                fillPasses = 0;
                stallKey = "";
                await Task.Delay(800, cancel);
                continue;
            }
            if (panel.Label is "Done" or "Open employer site")
                return (Queue.Paused, string.IsNullOrWhiteSpace(panel.Hint) || Queue.IsProgressReason(panel.Hint) ? panel.Label : panel.Hint);
            if (panel.Text.Contains("SKIPPED — Apply Now", StringComparison.OrdinalIgnoreCase))
                return (Queue.Skipped, "Apply Now is not supported.");

            await Task.Delay(700, cancel);
        }
        return (Queue.Paused, "This job took too long and was left for you.");
    }

    private async Task TryMarkJobrightAsync(CancellationToken cancel)
    {
        for (var i = 0; i < 8; i++)
        {
            cancel.ThrowIfCancellationRequested();
            if (await ui.ClickMarkJobrightAsync()) return;
            await Task.Delay(500, cancel);
        }
    }

    private static bool FormUnreachable(PanelState panel) =>
        panel.Text.Contains("could not find the Apply button", StringComparison.OrdinalIgnoreCase)
        || panel.Text.Contains("couldn’t reach the application form", StringComparison.OrdinalIgnoreCase)
        || panel.Text.Contains("couldn't reach the application form", StringComparison.OrdinalIgnoreCase)
        || panel.Text.Contains("didn't open", StringComparison.OrdinalIgnoreCase)
        || panel.Text.Contains("didn’t open", StringComparison.OrdinalIgnoreCase);

    private static string PauseReason(PanelState panel)
    {
        if (!string.IsNullOrWhiteSpace(panel.Hint) && panel.Hint != "Continue" && panel.Hint != "Needs your attention" && !Queue.IsProgressReason(panel.Hint)) return panel.Hint;
        if (panel.Text.Contains("could not find the Apply button", StringComparison.OrdinalIgnoreCase) || panel.Text.Contains("couldn’t reach the application form", StringComparison.OrdinalIgnoreCase) || panel.Text.Contains("didn't open", StringComparison.OrdinalIgnoreCase) || panel.Text.Contains("didn’t open", StringComparison.OrdinalIgnoreCase))
            return panel.Text.Length > 180 ? panel.Text[..180] : panel.Text;
        if (panel.Text.Contains("question", StringComparison.OrdinalIgnoreCase)) return "A question needs your answer.";
        if (panel.Text.Contains("CAPTCHA", StringComparison.OrdinalIgnoreCase) || panel.Text.Contains("security check", StringComparison.OrdinalIgnoreCase))
            return "A security check needs you.";
        if (panel.Text.Contains("sign in", StringComparison.OrdinalIgnoreCase)) return "A site wants you to sign in.";
        return "This job needs you before it can be submitted.";
    }

    private async Task FindTrainAndFillAsync(Dictionary<string, JsonObject> remembered, CancellationToken cancel)
    {
        try
        {
            var roles = mind.ResumeRoles(_currentKey);
            if (roles.Count > 0)
            {
                await browser.SendAsync(new JsonObject
                {
                    ["type"] = "AF_PRUNE_EXPERIENCE",
                    ["roles"] = roles,
                });
                await browser.SendAsync(new JsonObject
                {
                    ["type"] = "AF_ENSURE_EXPERIENCE",
                    ["roles"] = roles,
                });
            }
            var scan = await SendPageAsync("AF_SCAN_FIELDS");
            if (scan?["fields"] is JsonArray fields)
            {
                var blanks = new JsonArray();
                foreach (var node in fields)
                {
                    if (node is not JsonObject field) continue;
                    var current = (field["currentValue"].AsString() ?? "").Trim();
                    var query = FieldQuery(field);
                    var privacyFilled = ApplyFlow.Desktop.ApplyMind.FormScrape.IsPrivacyConsent(field["label"].AsString() ?? "", field["context"].AsString())
                        && !IsBlankValue(current) && mind.IsFitAnswer(query, current);
                    if (!privacyFilled && (CityAlreadyFilled(field, current) || (!IsBlankValue(current) && mind.IsFitAnswer(query, current) && !NeedsCityRefill(field, current)))) continue;
                    var copy = field.DeepClone()!.AsObject();
                    if (_currentKey is { Length: > 0 }) copy["jobKey"] = _currentKey;
                    blanks.Add(copy);
                }
                if (blanks.Count > 0) mind.FindAndTrain(blanks, _currentKey is { Length: > 0 } ? new JsonObject { ["jobKey"] = _currentKey } : null);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { }
        await FillRemainingAsync(remembered, cancel);
        await AskGptAndFillAsync(remembered, cancel);
    }

    private async Task AskGptAndFillAsync(Dictionary<string, JsonObject> remembered, CancellationToken cancel)
    {
        try
        {
            var scan = await SendPageAsync("AF_SCAN_FIELDS");
            if (scan?["fields"] is not JsonArray fields) return;
            var questions = new JsonArray();
            var pending = new List<JsonObject>();
            var filled = new JsonArray();
            var fluent = FluentChecked(fields);
            foreach (var node in fields)
            {
                if (node is not JsonObject field) continue;
                var control = field["control"].AsString() ?? "";
                var label = (field["label"].AsString() ?? "").Trim();
                var current = (field["currentValue"].AsString() ?? "").Trim();
                if (control is "file" || label.Length == 0) continue;
                var known = KnownListAnswer(field, IsBlankValue(current) ? null : current, fluent);
                if (!string.IsNullOrWhiteSpace(known) && (IsBlankValue(current) || NeedsLanguageLevelUpgrade(field, current, fluent))
                    && (IsSpokenLanguage(label) || NeedsLanguageLevelUpgrade(field, current, fluent)))
                {
                    var knownId = field["fieldId"].AsString() ?? "";
                    if (knownId.Length > 0)
                    {
                        var ok = await AnswerFieldAsync(knownId, known);
                        if (!ok) ok = await FillFieldAsync(knownId, known, control);
                        if (ok)
                        {
                            var copyKnown = field.DeepClone()!.AsObject();
                            copyKnown["currentValue"] = known;
                            if (_currentKey is { Length: > 0 }) copyKnown["jobKey"] = _currentKey;
                            remembered[label] = copyKnown;
                            continue;
                        }
                    }
                }
                var sensitive = field["sensitive"].AsString() ?? "";
                if ((sensitive == "legal_consent" || FormScrape.IsLegal(label, Strings(field["options"]), field["context"].AsString()))
                    && !FormScrape.IsPrivacyConsent(label, field["context"].AsString())) continue;
                var query = FieldQuery(field);
                if (!IsBlankValue(current))
                {
                    filled.Add(new JsonObject { ["question"] = label, ["answer"] = current });
                    if (CityAlreadyFilled(field, current) || (mind.IsFitAnswer(query, current) && !NeedsCityRefill(field, current)))
                        continue;
                }
                var fieldId = field["fieldId"].AsString() ?? "";
                if (fieldId.Length == 0 || _gptTried.Contains(fieldId + "|" + label)) continue;
                var copy = field.DeepClone()!.AsObject();
                pending.Add(copy);
                questions.Add(new JsonObject
                {
                    ["fieldId"] = field["fieldId"]?.DeepClone(),
                    ["question"] = label,
                    ["control"] = control.Length > 0 ? control : "text",
                    ["required"] = field["required"].AsBool() == true,
                    ["context"] = field["context"].AsString() ?? "",
                    ["options"] = field["options"]?.DeepClone() ?? new JsonArray(),
                });
            }
            if (pending.Count == 0) return;

            SetLabel(pending.Count == 1
                ? $"Asking GPT about “{pending[0]["label"].AsString()}”…"
                : $"Asking GPT about {pending.Count} unanswered questions…");

            var page = await SendPageAsync("AF_GET_PAGE_STATE");
            var context = mind.GptContext(_currentKey, filled);
            context["page"] = new JsonObject
            {
                ["url"] = page?["url"]?.DeepClone() ?? browser.JobsUrl,
                ["title"] = page?["title"]?.DeepClone(),
                ["company"] = page?["company"]?.DeepClone(),
                ["site"] = page?["siteName"]?.DeepClone() ?? page?["site"]?.DeepClone(),
                ["step"] = page?["step"]?.DeepClone(),
            };
            if (context["job"] is JsonObject job)
            {
                if (string.IsNullOrWhiteSpace(job["title"].AsString()) && page?["title"].AsString() is { Length: > 0 } title)
                    job["title"] = title;
                if (string.IsNullOrWhiteSpace(job["company"].AsString()) && page?["company"].AsString() is { Length: > 0 } pageCompany)
                    job["company"] = pageCompany;
            }

            var jobTitle = context["job"]?["title"].AsString() ?? page?["title"].AsString() ?? "this job";
            var company = context["job"]?["company"].AsString() ?? page?["company"].AsString() ?? "";
            _gptRequest = JsonUtil.Rid("aa");
            ChatResult result;
            try
            {
                var req = new JsonObject
                {
                    ["requestId"] = _gptRequest,
                    ["title"] = string.IsNullOrWhiteSpace(company) ? $"Apply — {jobTitle}" : $"Apply — {company} {jobTitle}",
                    ["prompt"] = GptAsk.Prompt(context, questions),
                    ["timeoutMs"] = 120_000,
                };
                result = gptPool.UsePool
                    ? await gptPool.CompleteAsync(req)
                    : await gpts.PrimaryClaude.CompleteAsync(req);
            }
            finally { _gptRequest = null; }

            cancel.ThrowIfCancellationRequested();
            if (!result.Ok || string.IsNullOrWhiteSpace(result.Text))
            {
                _gptNote = string.IsNullOrWhiteSpace(result.Detail) ? "GPT did not return an answer." : result.Detail;
                return;
            }
            var answers = GptAsk.Parse(result.Text);
            if (answers.Count == 0)
            {
                _gptNote = "GPT replied, but ApplyFlow could not read an application answer from that reply.";
                return;
            }
            foreach (var field in pending)
            {
                var fieldId = field["fieldId"].AsString() ?? "";
                var label = (field["label"].AsString() ?? "").Trim();
                if (fieldId.Length > 0) _gptTried.Add(fieldId + "|" + label);
            }

            var learned = new JsonArray();
            foreach (var field in pending)
            {
                cancel.ThrowIfCancellationRequested();
                var label = (field["label"].AsString() ?? "").Trim();
                var fieldKey = field["fieldId"].AsString() ?? "";
                var recommended = fieldKey.Length > 0 && answers.TryGetValue("id:" + fieldKey, out var byId) ? byId : GptAsk.MatchQuestion(answers, label);
                if (string.IsNullOrWhiteSpace(recommended)) continue;
                var query = FieldQuery(field);
                var fitted = mind.FitMappedAnswer(query, recommended);
                var control = field["control"].AsString() ?? "text";
                var choice = control is "combobox" or "select" or "checkbox" or "radio";
                if (string.IsNullOrWhiteSpace(fitted) && !choice && Strings(field["options"]).Length == 0)
                    fitted = recommended.Trim();
                fitted = KnownListAnswer(field, fitted, FluentChecked(fields));
                if (string.IsNullOrWhiteSpace(fitted) || IsBlankValue(fitted)) continue;
                var fieldId = field["fieldId"].AsString() ?? "";
                var ok = await AnswerFieldAsync(fieldId, fitted);
                if (!ok) ok = await FillFieldAsync(fieldId, fitted, control);
                if (!ok) continue;
                var copy = field.DeepClone()!.AsObject();
                copy["currentValue"] = fitted;
                if (_currentKey is { Length: > 0 }) copy["jobKey"] = _currentKey;
                learned.Add(copy);
                remembered[label] = copy;
            }
            if (learned.Count > 0)
            {
                try { mind.LearnSuccessfulApplication(learned); }
                catch (Exception) { }
                _gptNote = null;
            }
            else _gptNote = "GPT answered, but none of those answers could be filled on this form.";
            await RememberFilledAsync(remembered);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            _gptNote = string.IsNullOrWhiteSpace(e.Message) ? "GPT answering failed." : e.Message;
        }
    }

    private string GptPauseReason(int count, bool required)
    {
        var head = required
            ? (count == 1
                ? "A required question is still empty after ApplyMind and GPT tried to fill it."
                : $"{count} required questions are still empty after ApplyMind and GPT tried to fill them.")
            : (count == 1
                ? "A question still needs an answer after ApplyMind and GPT tried to fill it."
                : $"{count} questions still need answers after ApplyMind and GPT tried to fill them.");
        return string.IsNullOrWhiteSpace(_gptNote) ? head : head + " " + _gptNote;
    }

    private async Task FillRemainingAsync(Dictionary<string, JsonObject> remembered, CancellationToken cancel)
    {
        try
        {
            var scan = await SendPageAsync("AF_SCAN_FIELDS");
            if (scan?["fields"] is not JsonArray fields) return;
            RememberFields(remembered, fields);
            foreach (var node in fields)
            {
                cancel.ThrowIfCancellationRequested();
                if (node is not JsonObject field) continue;
                var control = field["control"].AsString() ?? "";
                var label = (field["label"].AsString() ?? "").Trim();
                var current = (field["currentValue"].AsString() ?? "").Trim();
                var sensitive = field["sensitive"].AsString() ?? "";
                if (control is "file" || label.Length == 0) continue;
                if ((sensitive == "legal_consent" || ApplyFlow.Desktop.ApplyMind.FormScrape.IsLegal(label, Strings(field["options"]), field["context"].AsString()))
                    && !ApplyFlow.Desktop.ApplyMind.FormScrape.IsPrivacyConsent(label, field["context"].AsString())) continue;
                var query = FieldQuery(field);
                var fluent = FluentChecked(fields);
                if (!NeedsLanguageLevelUpgrade(field, current, fluent) && (CityAlreadyFilled(field, current) || (!IsBlankValue(current) && mind.IsFitAnswer(query, current) && !NeedsCityRefill(field, current)))) continue;
                var answer = KnownListAnswer(field, NeedsLanguageLevelUpgrade(field, current, fluent) ? null : mind.Exact(query), fluent);
                if (string.IsNullOrWhiteSpace(answer)) continue;
                var fieldId = field["fieldId"].AsString() ?? "";
                if (fieldId.Length == 0) continue;
                var tryKey = fieldId + "|" + answer;
                _fillTries[tryKey] = _fillTries.GetValueOrDefault(tryKey) + 1;
                if (_fillTries[tryKey] > 3) continue;
                var filled = await AnswerFieldAsync(fieldId, answer);
                if (!filled) await FillFieldAsync(fieldId, answer, control);
            }
            await RememberFilledAsync(remembered);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { }
    }

    private async Task RememberFilledAsync(Dictionary<string, JsonObject> remembered)
    {
        try
        {
            var scan = await SendPageAsync("AF_SCAN_FIELDS");
            if (scan?["fields"] is JsonArray fields) RememberFields(remembered, fields);
        }
        catch (Exception) { }
    }

    private static void RememberFields(Dictionary<string, JsonObject> remembered, JsonArray fields)
    {
        foreach (var node in fields)
        {
            if (node is not JsonObject field) continue;
            var label = (field["label"].AsString() ?? "").Trim();
            var value = (field["currentValue"].AsString() ?? "").Trim();
            if (label.Length == 0 || IsBlankValue(value)) continue;
            remembered[label] = field.DeepClone()!.AsObject();
        }
    }

    private void LearnSuccessful(Dictionary<string, JsonObject> remembered)
    {
        if (remembered.Count == 0) return;
        var fields = new JsonArray();
        foreach (var field in remembered.Values) fields.Add(field.DeepClone());
        try { mind.LearnSuccessfulApplication(fields); }
        catch (Exception) { }
    }

    private async Task<bool> AnswerFieldAsync(string fieldId, string value)
    {
        try
        {
            var result = await browser.SendAsync(new JsonObject
            {
                ["type"] = "AF_ANSWER_FIELD",
                ["fieldId"] = fieldId,
                ["value"] = value,
            }) as JsonObject;
            return result?["ok"].AsBool() == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<bool> FillFieldAsync(string fieldId, string value, string control = "text")
    {
        try
        {
            var result = await browser.SendAsync(new JsonObject
            {
                ["type"] = "AF_FILL_FIELDS",
                ["instructions"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["fieldId"] = fieldId,
                        ["kind"] = "value",
                        ["value"] = value,
                        ["suggest"] = control is "combobox" or "select",
                    },
                },
            }) as JsonObject;
            if (result?["results"] is JsonArray rows)
            {
                var row = rows.OfType<JsonObject>().FirstOrDefault(item => item["fieldId"].AsString() == fieldId);
                return row?["ok"].AsBool() == true;
            }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<(bool Legal, List<string> Unmatched)> RemainingRequiredAsync()
    {
        var unmatched = new List<string>();
        var legal = false;
        try
        {
            var scan = await SendPageAsync("AF_SCAN_FIELDS");
            if (scan?["fields"] is not JsonArray fields) return (false, unmatched);
            foreach (var node in fields)
            {
                if (node is not JsonObject field) continue;
                var control = field["control"].AsString() ?? "";
                if (control == "file") continue;
                var current = (field["currentValue"].AsString() ?? "").Trim();
                var query = FieldQuery(field);
                if (CityAlreadyFilled(field, current) || (!IsBlankValue(current) && mind.IsFitAnswer(query, current) && !NeedsCityRefill(field, current))) continue;
                var required = field["required"].AsBool() == true;
                var sensitive = field["sensitive"].AsString() ?? "";
                var label = (field["label"].AsString() ?? "").Trim();
                if ((sensitive == "legal_consent" || ApplyFlow.Desktop.ApplyMind.FormScrape.IsLegal(label, Strings(field["options"]), field["context"].AsString()))
                    && !ApplyFlow.Desktop.ApplyMind.FormScrape.IsPrivacyConsent(label, field["context"].AsString()))
                {
                    legal = true;
                    continue;
                }
                if (!required) continue;
                unmatched.Add(label);
            }
        }
        catch (Exception) { }
        return (legal, unmatched);
    }

    private JsonObject FieldQuery(JsonObject field) => new()
    {
        ["question"] = (field["label"].AsString() ?? "").Trim(),
        ["control"] = field["control"].AsString() ?? "text",
        ["options"] = field["options"]?.DeepClone() ?? new JsonArray(),
        ["sensitive"] = field["sensitive"].AsString() ?? "",
        ["fieldContext"] = field["context"].AsString() ?? "",
        ["jobKey"] = _currentKey,
    };

    private static bool NeedsCityRefill(JsonObject field, string current)
    {
        var label = (field["label"].AsString() ?? "").Trim();
        var name = field["name"].AsString() ?? "";
        if (!label.Contains("location (city)", StringComparison.OrdinalIgnoreCase) && name != "candidate-location")
            return false;
        return current.Contains("other us city", StringComparison.OrdinalIgnoreCase)
            || current.Contains("other u.s. city", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CityAlreadyFilled(JsonObject field, string current)
    {
        if (IsBlankValue(current) || NeedsCityRefill(field, current)) return false;
        var label = (field["label"].AsString() ?? "").Trim();
        var name = field["name"].AsString() ?? "";
        var context = field["context"].AsString() ?? "";
        if (context.Contains("Work Experience", StringComparison.OrdinalIgnoreCase)) return false;
        if (!label.Contains("location (city)", StringComparison.OrdinalIgnoreCase) && name != "candidate-location" && !label.Equals("Location", StringComparison.OrdinalIgnoreCase) && !label.Equals("City", StringComparison.OrdinalIgnoreCase))
            return false;
        return current.Length > 2
            && !current.Equals("Location (City)", StringComparison.OrdinalIgnoreCase)
            && !current.Equals("Location (City)*", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ApplyStillWorking(PanelState panel)
    {
        var text = $"{panel.Label} {panel.Hint}";
        return text.Contains("Filling", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Opening", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Reading this step", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Replacing your resume", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Attaching", StringComparison.OrdinalIgnoreCase)
            || panel.Label.EndsWith("…")
            || panel.Label.EndsWith("...");
    }

    private static bool FluentChecked(JsonArray fields) =>
        fields.OfType<JsonObject>().Any(field =>
        {
            var label = field["label"].AsString() ?? "";
            var current = (field["currentValue"].AsString() ?? "").Trim();
            return label.Contains("fluent", StringComparison.OrdinalIgnoreCase)
                && (current.Equals("checked", StringComparison.OrdinalIgnoreCase) || current.Contains("fluent", StringComparison.OrdinalIgnoreCase));
        });

    private static bool NeedsLanguageLevelUpgrade(JsonObject field, string current, bool fluent)
    {
        if (!fluent) return false;
        var label = CleanLabel(field["label"].AsString());
        return IsLanguageLevel(label) && (IsBlankValue(current) || IsBeginnerLevel(current));
    }

    private static string? KnownListAnswer(JsonObject field, string? answer, bool fluent)
    {
        var label = CleanLabel(field["label"].AsString());
        var options = Strings(field["options"]).Where(option => !IsBlankValue(option)).ToArray();
        var current = (field["currentValue"].AsString() ?? "").Trim();
        if (IsSpokenLanguage(label) && (string.IsNullOrWhiteSpace(answer) || IsBlankValue(answer) || answer.Contains("English", StringComparison.OrdinalIgnoreCase)))
            return options.FirstOrDefault(option => option.Equals("English", StringComparison.OrdinalIgnoreCase) || option.StartsWith("English", StringComparison.OrdinalIgnoreCase)) ?? "English";
        if (AsksForRemoteWorkStates(label) && (string.IsNullOrWhiteSpace(answer) || !answer.Contains("Wyoming", StringComparison.OrdinalIgnoreCase) || !answer.Contains("Alabama", StringComparison.OrdinalIgnoreCase)))
            return "Alabama, Arizona, Arkansas, California, Colorado, Connecticut, Delaware, Florida, Georgia, Idaho, Illinois, Indiana, Iowa, Kansas, Kentucky, Louisiana, Maine, Maryland, Massachusetts, Michigan, Minnesota, Mississippi, Missouri, Montana, Nebraska, Nevada, New Hampshire, New Jersey, New Mexico, New York, North Carolina, North Dakota, Ohio, Oklahoma, Oregon, Pennsylvania, Rhode Island, South Carolina, South Dakota, Tennessee, Texas, Utah, Vermont, Virginia, Washington, West Virginia, Wisconsin, Wyoming";
        if (IsLanguageLevel(label) && fluent && (string.IsNullOrWhiteSpace(answer) || IsBlankValue(answer) || IsBeginnerLevel(answer) || IsBeginnerLevel(current)))
            return options.FirstOrDefault(option => option.Contains("C2", StringComparison.OrdinalIgnoreCase) || option.Contains("Native", StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault(option => option.Contains("Fluent", StringComparison.OrdinalIgnoreCase))
                ?? options.FirstOrDefault(option => option.Contains("C1", StringComparison.OrdinalIgnoreCase) || option.Contains("Advanced", StringComparison.OrdinalIgnoreCase))
                ?? "C2 (Proficient/Native Speaker)";
        if (string.IsNullOrWhiteSpace(answer) || IsBlankValue(answer)) return null;
        return answer.Trim();
    }

    private static bool AsksForRemoteWorkStates(string label)
    {
        var text = label.ToLowerInvariant();
        if (!text.Contains("state")) return false;
        if (text.Contains("current location") || text.Contains("city, state")) return false;
        return text.Contains("remote") || text.Contains("able to work");
    }

    private static bool IsSpokenLanguage(string label) =>
        label.Equals("Language", StringComparison.OrdinalIgnoreCase) || label.Equals("Languages", StringComparison.OrdinalIgnoreCase);

    private static bool IsLanguageLevel(string label) =>
        label.Equals("Level", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Overall", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Proficiency", StringComparison.OrdinalIgnoreCase)
        || label.Equals("Language proficiency", StringComparison.OrdinalIgnoreCase);

    private static bool IsBeginnerLevel(string? value)
    {
        var text = (value ?? "").Trim();
        return text.StartsWith("A1", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("A2", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Elementary", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Beginner", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Basic", StringComparison.OrdinalIgnoreCase);
    }

    private static string CleanLabel(string? label) => (label ?? "").Trim().TrimEnd('*', '✱', ' ');

    private static bool IsBlankValue(string value)
    {
        var text = value.Trim();
        return text.Length == 0
            || text.Equals("select", StringComparison.OrdinalIgnoreCase)
            || text.Equals("select one", StringComparison.OrdinalIgnoreCase)
            || text.Equals("choose one", StringComparison.OrdinalIgnoreCase)
            || text.Equals("start typing...", StringComparison.OrdinalIgnoreCase)
            || text.Equals("pick date...", StringComparison.OrdinalIgnoreCase)
            || text.Equals("search", StringComparison.OrdinalIgnoreCase)
            || text.Equals("loading...", StringComparison.OrdinalIgnoreCase);
    }

    private static string[] Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(item => item.AsString() ?? "").Where(text => text.Length > 0).ToArray()
            : [];

    private async Task<JsonObject?> SendPageAsync(string type) =>
        await browser.SendAsync(new JsonObject { ["type"] = type }) as JsonObject;

    private void SetLabel(string label)
    {
        _label = label;
        Publish();
    }

    private void Publish() => emit("autoApply:status", Status());
}
