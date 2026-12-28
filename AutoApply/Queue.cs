using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Data;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.AutoApply;

internal sealed record QueueJob(
    string JobKey,
    string? JobId,
    string Url,
    string Title,
    string Company,
    string Status,
    string? Reason,
    string Source,
    string CreatedAt,
    string UpdatedAt);

internal sealed class Queue(Func<Store> store)
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Applied = "applied";
    public const string Paused = "paused";
    public const string Skipped = "skipped";

    private Store Db => store();

    public void RecoverInterrupted()
    {
        var now = JsonUtil.Now();
        Db.Exec("UPDATE auto_apply_jobs SET status = $q, updated_at = $t WHERE status = $r",
            ("$q", Queued), ("$t", now), ("$r", Running));
        NormalizePausedReasons();
    }

    public void NormalizePausedReasons()
    {
        foreach (var job in List(Paused))
        {
            if (!IsProgressReason(job.Reason)) continue;
            Mark(job.JobKey, Paused, "Stopped before this job finished.");
        }
    }

    public static bool IsProgressReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return false;
        var text = reason.Trim();
        if (text.EndsWith('…') || text.EndsWith("...")) return true;
        if (text.Contains("company name research", StringComparison.OrdinalIgnoreCase)) return true;
        return text.StartsWith("Starting ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Waiting ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Researching ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Generating ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Writing ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Opening ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Reading ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Tailoring ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Preparing ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Applying ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Filling ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Jobright list:", StringComparison.OrdinalIgnoreCase);
    }

    public void UpsertFound(string jobKey, string? jobId, string url, string title, string company, string source)
    {
        var now = JsonUtil.Now();
        var existing = Get(jobKey);
        if (existing is { Status: Applied or Paused or Running }) return;
        if (AlreadyApplied(jobKey))
        {
            Save(new QueueJob(jobKey, jobId, url, title, company, Skipped, "Already applied.", source, existing?.CreatedAt ?? now, now));
            return;
        }
        if (existing is { Status: Skipped }) return;
        Save(new QueueJob(jobKey, jobId, url, title, company, Queued, null, source, existing?.CreatedAt ?? now, now));
    }

    public void UpdateDetails(string jobKey, string? title, string? company)
    {
        var existing = Get(jobKey);
        if (existing is null) return;
        var nextTitle = string.IsNullOrWhiteSpace(title) ? existing.Title : title.Trim();
        var nextCompany = string.IsNullOrWhiteSpace(company) ? existing.Company : company.Trim();
        if (nextTitle == existing.Title && nextCompany == existing.Company) return;
        Save(existing with { Title = nextTitle, Company = nextCompany, UpdatedAt = JsonUtil.Now() });
    }

    public List<QueueJob> List(string? status = null)
    {
        DropApplied();
        return Db.Query(status is null
                ? "SELECT * FROM auto_apply_jobs ORDER BY updated_at DESC"
                : "SELECT * FROM auto_apply_jobs WHERE status = $s ORDER BY updated_at DESC",
            status is null ? [] : [("$s", status)])
            .Select(FromRow).ToList();
    }

    public QueueJob? NextQueued()
    {
        DropApplied();
        return Db.Query("SELECT * FROM auto_apply_jobs WHERE status = $s ORDER BY created_at LIMIT 1", ("$s", Queued))
            .Select(FromRow).FirstOrDefault();
    }

    public QueueJob? NextQueuedResumeReady()
    {
        DropApplied();
        return Db.Query(@"SELECT j.* FROM auto_apply_jobs j
            INNER JOIN applications a ON a.job_key = j.job_key
            WHERE j.status = $s AND a.stage = 'Resume Ready'
            ORDER BY a.date_prepared DESC LIMIT 1", ("$s", Queued))
            .Select(FromRow).FirstOrDefault();
    }

    public int EnqueueResumeReady()
    {
        DropApplied();
        var n = 0;
        foreach (var row in Db.Query("SELECT job_key, job_url, title, company FROM applications WHERE stage = 'Resume Ready' ORDER BY date_prepared DESC"))
        {
            var jobKey = row["job_key"]?.ToString() ?? "";
            var company = row["company"]?.ToString() ?? "";
            if (jobKey.Length == 0 || AlreadyApplied(jobKey)) continue;
            if (company.Contains("OpenAI", StringComparison.OrdinalIgnoreCase)) continue;
            var jobId = jobKey.StartsWith("jobright:", StringComparison.OrdinalIgnoreCase) ? jobKey["jobright:".Length..] : null;
            var url = row["job_url"]?.ToString();
            if (string.IsNullOrWhiteSpace(url) && jobId is { Length: > 0 })
                url = "https://jobright.ai/jobs/info/" + jobId;
            if (string.IsNullOrWhiteSpace(url)) continue;
            var existing = Get(jobKey);
            if (existing is { Status: Skipped } && (existing.Reason ?? "").Contains("Apply Now", StringComparison.OrdinalIgnoreCase))
                continue;
            var now = JsonUtil.Now();
            Save(new QueueJob(jobKey, jobId, url, row["title"]?.ToString() ?? "", company, Queued, null, "resume-ready", existing?.CreatedAt ?? now, now));
            n++;
        }
        return n;
    }

    public QueueJob? Get(string jobKey) =>
        Db.Query("SELECT * FROM auto_apply_jobs WHERE job_key = $k", ("$k", jobKey)).Select(FromRow).FirstOrDefault();

    public void Mark(string jobKey, string status, string? reason)
    {
        Db.Exec("UPDATE auto_apply_jobs SET status = $s, reason = $r, updated_at = $t WHERE job_key = $k",
            ("$s", status), ("$r", reason), ("$t", JsonUtil.Now()), ("$k", jobKey));
    }

    public int RequeuePaused(string? jobKey = null)
    {
        var n = 0;
        foreach (var job in jobKey is null ? List(Paused) : Get(jobKey) is { Status: Paused } one ? [one] : [])
        {
            if (AlreadyApplied(job.JobKey))
            {
                Mark(job.JobKey, Skipped, "Already applied.");
                continue;
            }
            Mark(job.JobKey, Queued, "Retrying later.");
            n++;
        }
        return n;
    }

    public void MarkApplied(string jobKey)
    {
        if (Get(jobKey) is null) return;
        Mark(jobKey, Applied, null);
    }

    public void DropApplied()
    {
        foreach (var job in Db.Query("SELECT * FROM auto_apply_jobs WHERE status IN ($p, $q, $r)",
                     ("$p", Paused), ("$q", Queued), ("$r", Running)).Select(FromRow).ToList())
        {
            if (AlreadyApplied(job.JobKey)) Mark(job.JobKey, Applied, null);
        }
    }

    public int Count(string status)
    {
        DropApplied();
        return Convert.ToInt32(Db.Scalar("SELECT COUNT(*) FROM auto_apply_jobs WHERE status = $s", ("$s", status)) ?? 0);
    }

    public int AppliedToday()
    {
        var start = DateTime.UtcNow.Date.ToString("yyyy-MM-dd");
        return Convert.ToInt32(Db.Scalar(
            "SELECT COUNT(*) FROM auto_apply_jobs WHERE status = $s AND updated_at >= $d",
            ("$s", Applied), ("$d", start)) ?? 0);
    }

    public object Snapshot()
    {
        DropApplied();
        NormalizePausedReasons();
        return new
        {
            queued = Count(Queued),
            running = Count(Running),
            applied = Count(Applied),
            paused = Count(Paused),
            skipped = Count(Skipped),
            pausedJobs = List(Paused).Take(50).Select(JobDto).ToList(),
            jobs = List().Take(80).Select(j => new { j.JobKey, j.Title, j.Company, j.Url, j.Status, j.Reason, j.UpdatedAt }).ToList(),
        };
    }

    public object Jobs() => List().Take(80).Select(j => new { j.JobKey, j.Title, j.Company, j.Url, j.Status, j.Reason, j.UpdatedAt }).ToList();

    private static object JobDto(QueueJob j) => new { j.JobKey, j.Title, j.Company, j.Url, j.Reason, j.UpdatedAt };

    public bool AlreadyApplied(string jobKey)
    {
        foreach (var row in Db.Query("SELECT data FROM applications WHERE job_key = $k", ("$k", jobKey)))
        {
            if (JsonUtil.ParseNode(row["data"]?.ToString()) is not JsonObject rec) continue;
            var stage = rec["stage"].AsString() ?? "";
            if (!string.IsNullOrEmpty(rec["dateApplied"].AsString())) return true;
            if (stage is "Applied" or "Recruiter Contacted" or "Interview" or "Technical Interview" or "Offer" or "Rejected" or "No Response")
                return true;
        }
        return false;
    }

    private void Save(QueueJob job) =>
        Db.Exec(@"INSERT INTO auto_apply_jobs(job_key, job_id, url, title, company, status, reason, source, created_at, updated_at)
                  VALUES ($k, $id, $u, $title, $c, $s, $r, $src, $created, $updated)
                  ON CONFLICT(job_key) DO UPDATE SET job_id = excluded.job_id, url = excluded.url, title = excluded.title,
                    company = excluded.company, status = excluded.status, reason = excluded.reason, source = excluded.source, updated_at = excluded.updated_at",
            ("$k", job.JobKey), ("$id", job.JobId), ("$u", job.Url), ("$title", job.Title), ("$c", job.Company),
            ("$s", job.Status), ("$r", job.Reason), ("$src", job.Source), ("$created", job.CreatedAt), ("$updated", job.UpdatedAt));

    private static QueueJob FromRow(Dictionary<string, object?> r) => new(
        r["job_key"]?.ToString() ?? "",
        r["job_id"]?.ToString(),
        r["url"]?.ToString() ?? "",
        r["title"]?.ToString() ?? "",
        r["company"]?.ToString() ?? "",
        r["status"]?.ToString() ?? Queued,
        r["reason"]?.ToString(),
        r["source"]?.ToString() ?? "jobright",
        r["created_at"]?.ToString() ?? "",
        r["updated_at"]?.ToString() ?? "");
}
