using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Claude;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.Chat;

internal static class ResumeJson
{
    public static ChatResult Normalize(ChatResult result, JsonObject req)
    {
        if (!result.Ok || result.Text is not { Length: > 0 } text) return result;
        var job = ChatJob.From(req);
        if (job.Kind != ChatKind.Resume) return result;
        return NormalizeText(text, job.Prompt, job.Title) is { } next
            ? result with { Text = next }
            : ChatResult.Fail("input", "The GPT reply was not a usable resume JSON.");
    }

    public static string? NormalizeText(string text, string prompt, string title = "")
    {
        var json = ClaudeReply.ParseJson(text, prompt) ?? (ClaudeReply.Parses(text) ? text : null);
        if (json is null) return null;
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (Exception) { return null; }
        if (node is not JsonObject obj) return null;

        var jobs = CandidateJobs(prompt);
        var experience = Experience(obj, jobs);
        if (experience.Count == 0) return null;
        if (jobs.Count > 0 && experience.Count != jobs.Count) return null;

        var skillGroups = SkillGroups(obj);
        if (skillGroups.Count == 0) return null;

        var jd = JobDescription(prompt);
        var company = Text(obj, "company_name")
            ?? Text(obj["tailoring"] as JsonObject, "jdCompany")
            ?? jd.Company
            ?? TitleCompany(title)
            ?? "";
        var role = Text(obj, "role_title")
            ?? Text(obj, "targetTitle")
            ?? Text(obj, "headline")
            ?? Text(obj["tailoring"] as JsonObject, "jdTitle")
            ?? jd.Title
            ?? TitleRole(title)
            ?? jobs.FirstOrDefault()?.Title
            ?? "";
        var subtitle = Text(obj, "subtitle") ?? Text(obj, "headline") ?? role;
        var summary = Text(obj, "summary") ?? Text(obj, "professional_summary") ?? Text(obj, "professionalSummary") ?? "";
        var letter = Text(obj, "cover_letter") ?? Text(obj, "coverLetter") ?? CoverLetter(company, role, summary);

        if (role.Length == 0 || subtitle.Length == 0 || summary.Length == 0 || letter.Length == 0)
            return null;

        var normalized = new JsonObject
        {
            ["company_name"] = company,
            ["role_title"] = role,
            ["subtitle"] = subtitle,
            ["summary"] = summary,
            ["cover_letter"] = letter,
            ["skill_groups"] = skillGroups,
            ["additional_categories"] = Categories(obj["additional_categories"]),
            ["experience"] = experience,
        };
        return JsonUtil.Stringify(normalized);
    }

    private static JsonArray Experience(JsonObject obj, List<CandidateJob> jobs)
    {
        var source = obj["experience"] as JsonArray ?? [];
        var rows = new List<JsonObject>();
        foreach (var item in source)
            if (item is JsonObject row) rows.Add(row);

        var output = new JsonArray();
        var count = jobs.Count > 0 ? jobs.Count : rows.Count;
        for (var i = 0; i < count; i++)
        {
            var job = i < jobs.Count ? jobs[i] : null;
            var row = Match(rows, job, i);
            if (row is null) continue;
            var company = job?.Company ?? Text(row, "company") ?? "";
            var role = job?.Title ?? Text(row, "role_title") ?? Text(row, "role") ?? Text(row, "title") ?? "";
            var location = job?.Location ?? Text(row, "location") ?? "";
            var dates = Text(row, "dates") ?? Dates(row, job);
            var description = Text(row, "role_description") ?? Text(row, "companyContext") ?? Text(row, "description") ?? "";
            var bullets = Bullets(row);
            if (company.Length == 0 || role.Length == 0 || dates.Length == 0 || description.Length == 0 || bullets.Count == 0)
                continue;
            var next = new JsonArray();
            foreach (var bullet in bullets) next.Add(bullet);
            output.Add(new JsonObject
            {
                ["company"] = company,
                ["role_title"] = role,
                ["location"] = location,
                ["dates"] = dates,
                ["role_description"] = description,
                ["bullets"] = next,
            });
        }
        return output;
    }

    private static JsonObject? Match(List<JsonObject> rows, CandidateJob? job, int index)
    {
        if (job is not null)
        {
            var byId = rows.FirstOrDefault(row => string.Equals(Text(row, "id"), job.Id, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return byId;
            var byCompany = rows.FirstOrDefault(row => string.Equals(Text(row, "company"), job.Company, StringComparison.OrdinalIgnoreCase));
            if (byCompany is not null) return byCompany;
        }
        return index < rows.Count ? rows[index] : null;
    }

    private static string Dates(JsonObject row, CandidateJob? job)
    {
        var start = Text(row, "start") ?? Text(row, "startDate") ?? Text(row, "start_date") ?? job?.Start ?? "";
        var end = Text(row, "end") ?? Text(row, "endDate") ?? Text(row, "end_date") ?? job?.End ?? "";
        if (start.Length == 0) return "";
        if (end.Length == 0 || Regex.IsMatch(end, "^(present|current|now)$", RegexOptions.IgnoreCase)) end = "Present";
        return $"{start} – {end}";
    }

    private static List<string> Bullets(JsonObject row)
    {
        var bullets = new List<string>();
        if (row["bullets"] is JsonArray list)
        {
            foreach (var item in list)
                if (item.AsString() is { Length: > 0 } text) bullets.Add(text.Trim());
        }
        return bullets;
    }

    private static JsonArray SkillGroups(JsonObject obj)
    {
        var groups = Categories(obj["skill_groups"]);
        if (groups.Count > 0) return groups;
        if (obj["coreSkills"] is JsonArray core)
        {
            var output = new JsonArray();
            foreach (var item in core)
            {
                if (item is not JsonObject row) continue;
                var category = Text(row, "category") ?? "Skills";
                var skills = Items(row["skills"] ?? row["items"]);
                if (skills.Count > 0) output.Add(new JsonObject { ["category"] = category, ["items"] = skills });
            }
            if (output.Count > 0) return output;
        }
        if (obj["skills"] is JsonArray flat)
        {
            var items = Items(flat);
            if (items.Count > 0)
            {
                var one = new JsonArray();
                one.Add(new JsonObject { ["category"] = "Skills", ["items"] = items });
                return one;
            }
        }
        return [];
    }

    private static JsonArray Categories(JsonNode? node)
    {
        var output = new JsonArray();
        if (node is not JsonArray list) return output;
        foreach (var item in list)
        {
            if (item is not JsonObject row) continue;
            var category = Text(row, "category") ?? Text(row, "group") ?? Text(row, "name");
            var items = Items(row["items"] ?? row["skills"]);
            if (category is null || items.Count == 0) continue;
            output.Add(new JsonObject { ["category"] = category, ["items"] = items });
        }
        return output;
    }

    private static JsonArray Items(JsonNode? node)
    {
        var items = new JsonArray();
        if (node is not JsonArray list) return items;
        foreach (var value in list)
            if (value.AsString() is { Length: > 0 } text) items.Add(text);
        return items;
    }

    private static List<CandidateJob> CandidateJobs(string prompt)
    {
        var start = prompt.IndexOf("<CANDIDATE>", StringComparison.Ordinal);
        var end = prompt.IndexOf("</CANDIDATE>", StringComparison.Ordinal);
        if (start < 0 || end <= start) return [];
        var raw = prompt[(start + "<CANDIDATE>".Length)..end].Trim();
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject obj || obj["jobs"] is not JsonArray jobs) return [];
            var list = new List<CandidateJob>();
            foreach (var item in jobs)
            {
                if (item is not JsonObject job) continue;
                list.Add(new CandidateJob(
                    Text(job, "id") ?? "",
                    Text(job, "company") ?? "",
                    Text(job, "role_title") ?? Text(job, "title") ?? "",
                    Text(job, "location") ?? "",
                    Text(job, "start") ?? Text(job, "startDate") ?? Text(job, "start_date") ?? "",
                    Text(job, "end") ?? Text(job, "endDate") ?? Text(job, "end_date") ?? ""));
            }
            return list;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static (string? Company, string? Title) JobDescription(string prompt)
    {
        var marker = prompt.LastIndexOf("JOB DESCRIPTION", StringComparison.Ordinal);
        if (marker < 0) return (null, null);
        var brace = prompt.IndexOf('{', marker);
        if (brace < 0) return (null, null);
        try
        {
            if (JsonNode.Parse(ExtractObject(prompt[brace..])) is not JsonObject obj) return (null, null);
            return (Text(obj, "company"), Text(obj, "title"));
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    private static string ExtractObject(string text)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') inString = false;
                continue;
            }
            if (ch == '"') inString = true;
            else if (ch == '{') depth++;
            else if (ch == '}' && --depth == 0) return text[..(i + 1)];
        }
        return text;
    }

    private static string CoverLetter(string company, string role, string summary)
    {
        var target = company.Length > 0 && role.Length > 0
            ? $"the {role} role at {company}"
            : role.Length > 0 ? $"the {role} role" : "this role";
        return $"Dear Hiring Manager,\n\nI am writing to apply for {target}. {summary}\n\nThank you for considering my application.";
    }

    private static string? TitleCompany(string title)
    {
        var parts = SplitTitle(title);
        return parts.Company;
    }

    private static string? TitleRole(string title)
    {
        var parts = SplitTitle(title);
        return parts.Role;
    }

    private static (string? Company, string? Role) SplitTitle(string title)
    {
        var text = Regex.Replace(title ?? "", @"^(Research|Titles)\s*[—-]\s*", "", RegexOptions.IgnoreCase).Trim();
        var at = text.IndexOf(" — ", StringComparison.Ordinal);
        if (at < 0) at = text.IndexOf(" - ", StringComparison.Ordinal);
        if (at <= 0 || at + 3 >= text.Length) return (null, null);
        return (text[..at].Trim(), text[(at + 3)..].Trim());
    }

    private static string? Text(JsonObject? obj, string key)
    {
        var value = obj?[key].AsString()?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private sealed record CandidateJob(string Id, string Company, string Title, string Location, string Start, string End);
}
