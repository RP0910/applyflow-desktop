using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Browser;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.AutoApply;

internal sealed class Runner(
    Queue queue,
    JobsBrowser browser,
    UiDriver ui,
    Func<Task> ensureReady,
    Action showApply,
    Action<string, object?> emit,
    Action<string, string> notify)
{
    public const int DailyCap = 25;
    private static readonly TimeSpan BetweenJobs = TimeSpan.FromSeconds(8);
    private CancellationTokenSource? _cancel;
    private Task? _loop;
    private string _label = "Idle";
    private string? _currentKey;

    public bool Running => _loop is { IsCompleted: false };

    public object Status() => new
    {
        running = Running,
        label = _label,
        currentJobKey = _currentKey,
        source = "jobright",
        dailyCap = DailyCap,
        appliedToday = queue.AppliedToday(),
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
        queue.RecoverInterrupted();
        _cancel = new CancellationTokenSource();
        _loop = RunAsync(_cancel.Token);
        Publish();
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
            await CollectAsync(cancel);

            while (!cancel.IsCancellationRequested)
            {
                if (queue.AppliedToday() >= DailyCap)
                {
                    SetLabel($"Daily limit of {DailyCap} applications reached.");
                    notify("Auto Apply paused", $"ApplyFlow reached today's limit of {DailyCap} Jobright applications.");
                    break;
                }

                var job = queue.NextQueued();
                if (job is null)
                {
                    await CollectAsync(cancel);
                    job = queue.NextQueued();
                    if (job is null)
                    {
                        SetLabel(queue.Count(Queue.Paused) > 0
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
                    if (outcome.Status == Queue.Paused)
                    {
                        var paused = queue.Get(job.JobKey) ?? job;
                        notify("Job paused", string.IsNullOrWhiteSpace(paused.Company)
                            ? $"{paused.Title}: {outcome.Reason}"
                            : $"{paused.Title} at {paused.Company}: {outcome.Reason}");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e)
                {
                    queue.Mark(job.JobKey, Queue.Paused, e.Message);
                    notify("Job paused", $"{job.Title} at {job.Company}: {e.Message}");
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
        while (Environment.TickCount64 - started < 15 * 60_000)
        {
            cancel.ThrowIfCancellationRequested();
            var panel = await ui.ReadAsync();
            if (panel.Label is "Applied" or "Back to search results")
                return (Queue.Applied, null);
            if (queue.AlreadyApplied(_currentKey ?? ""))
                return (Queue.Applied, null);

            if (!submitted && !panel.Disabled && panel.Label == "Submit application")
            {
                submitted = await ui.ClickPrimaryAsync("Submit application");
                await Task.Delay(800, cancel);
                continue;
            }

            if (panel.Label is "Return to application")
            {
                await ReleasePanelAsync(cancel);
                continue;
            }
            if (panel.Label is "Continue")
            {
                var stayed = true;
                for (var i = 0; i < 16; i++)
                {
                    await Task.Delay(700, cancel);
                    panel = await ui.ReadAsync();
                    if (panel.Label is not "Continue") { stayed = false; break; }
                }
                if (stayed) return (Queue.Paused, PauseReason(panel));
                continue;
            }
            if (panel.Label is "Done" or "Open employer site")
                return (Queue.Paused, string.IsNullOrWhiteSpace(panel.Hint) || Queue.IsProgressReason(panel.Hint) ? panel.Label : panel.Hint);
            if (panel.Text.Contains("SKIPPED — Apply Now", StringComparison.OrdinalIgnoreCase))
                return (Queue.Skipped, "Apply Now is not supported.");
            if (panel.Label.Contains("question", StringComparison.OrdinalIgnoreCase))
                return (Queue.Paused, panel.Label);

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

    private async Task<JsonObject?> SendPageAsync(string type) =>
        await browser.SendAsync(new JsonObject { ["type"] = type }) as JsonObject;

    private void SetLabel(string label)
    {
        _label = label;
        Publish();
    }

    private void Publish() => emit("autoApply:status", Status());
}
