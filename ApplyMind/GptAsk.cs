using System.Text;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.ApplyMind;

internal static class GptAsk
{
    public const string Task = "application_answer";
    public const int MaxPromptChars = 12_000;

    public static string Prompt(JsonObject context, JsonArray questions)
    {
        var text = new StringBuilder();
        text.AppendLine("{\"task\":\"application_answer\"}");
        text.AppendLine("You are answering job-application questions for this candidate so ApplyFlow can keep applying without stopping.");
        text.AppendLine("Use only the candidate facts, resume, job, and already-filled answers below. Do not invent employers, degrees, dates, or legal status.");
        text.AppendLine("If a question lists options, reply with the exact option text from that list. For a multi-select checkbox, you may return several exact options separated by \" | \".");
        text.AppendLine("If a question asks you to select three options, return exactly three exact options separated by \" | \".");
        text.AppendLine("Never answer a Yes/No dropdown or combobox with \"checked\". Use Yes or No, or the exact option text.");
        text.AppendLine("Never answer with \"Select One\", \"Select\", \"Choose One\", or another placeholder. Those are not answers.");
        text.AppendLine("If the question is Language and English is one of the options, answer English.");
        text.AppendLine("If How did you hear lists categories such as Job Board, Career Websites, or Employee Referral, answer with the specific source inside that category, for example Indeed. Do not answer with only the category name.");
        text.AppendLine("If the question is a language Level or Overall proficiency and the form says the candidate is fluent, choose the C2, Native, Fluent, or Advanced option. Do not choose A1, A2, Elementary, or Beginner.");
        text.AppendLine("If the question asks which US states the candidate can work in for a remote job, list every mainland US state. Do not answer with only the home state, and do not answer All.");
        text.AppendLine("If a voluntary demographic question has no fact and the list includes Prefer not to say, that option is allowed.");
        text.AppendLine("If a question asks you to describe, explain, or say why, write at least two sentences.");
        text.AppendLine("Each Work Experience Role Description must use that job's own resume bullets. Match the company, title, and dates in the field context. Do not reuse one description for every job.");
        text.AppendLine("A Work Experience Location is that employer's location from the resume, not the candidate's home address.");
        text.AppendLine("Return JSON only, with no markdown:");
        text.AppendLine("{\"task\":\"application_answer\",\"answers\":[{\"fieldId\":\"...\",\"question\":\"...\",\"answer\":\"...\"}]}");
        text.AppendLine("When a Field id is listed, copy that same fieldId onto the answer.");
        text.AppendLine();
        text.AppendLine("QUESTIONS");
        var n = 1;
        foreach (var node in questions.OfType<JsonObject>())
        {
            var question = (node["question"].AsString() ?? "").Trim();
            if (question.Length == 0) continue;
            text.Append(n++).Append(". Question: ").AppendLine(question);
            var fieldId = (node["fieldId"].AsString() ?? "").Trim();
            if (fieldId.Length > 0) text.Append("   Field id: ").AppendLine(fieldId);
            text.Append("   Control: ").AppendLine(node["control"].AsString() ?? "text");
            if (node["required"].AsBool() == true) text.AppendLine("   Required: yes");
            var help = (node["context"].AsString() ?? "").Trim();
            if (help.Length > 0 && !help.Equals(question, StringComparison.OrdinalIgnoreCase))
                text.Append("   Field context: ").AppendLine(Trim(help, 400));
            var options = Strings(node["options"]);
            if (options.Length > 0)
            {
                text.AppendLine("   Possible answers:");
                foreach (var option in options.Take(60))
                    text.Append("   - ").AppendLine(option);
            }
            else text.AppendLine("   Possible answers: free text");
        }
        text.AppendLine();
        text.AppendLine("CANDIDATE");
        text.AppendLine(Compact(SlimCandidate(context["candidate"]), 1800));
        text.AppendLine();
        text.AppendLine("SAVED ANSWERS");
        text.AppendLine(Compact(SlimAnswers(context["savedAnswers"]), 1800));
        text.AppendLine();
        text.AppendLine("ALREADY FILLED");
        text.AppendLine(Compact(context["filled"], 1200));
        text.AppendLine();
        text.AppendLine("JOB");
        text.AppendLine(Compact(SlimJob(context["job"]), 1800));
        text.AppendLine();
        text.AppendLine("RESUME");
        text.AppendLine(Compact(context["resume"], 4500));
        text.AppendLine();
        text.AppendLine("PAGE");
        text.AppendLine(Compact(context["page"], 400));
        var prompt = text.ToString();
        return prompt.Length <= MaxPromptChars ? prompt : prompt[..MaxPromptChars];
    }

    public static Dictionary<string, string> Parse(string? reply)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(reply)) return found;
        var json = ExtractObject(reply);
        if (json is null) return found;
        if (json["answers"] is JsonArray answers)
        {
            foreach (var node in answers.OfType<JsonObject>())
            {
                var question = (node["question"].AsString() ?? "").Trim();
                var answer = (node["answer"].AsString() ?? node["value"].AsString() ?? "").Trim();
                var fieldId = (node["fieldId"].AsString() ?? node["field_id"].AsString() ?? "").Trim();
                if (fieldId.Length > 0 && answer.Length > 0) found["id:" + fieldId] = answer;
                if (question.Length > 0 && answer.Length > 0 && !found.ContainsKey(question)) found[question] = answer;
            }
        }
        var singleQuestion = (json["question"].AsString() ?? "").Trim();
        var singleAnswer = (json["answer"].AsString() ?? json["recommended_answer"].AsString() ?? "").Trim();
        if (singleQuestion.Length > 0 && singleAnswer.Length > 0) found[singleQuestion] = singleAnswer;
        else if (found.Count == 0 && singleAnswer.Length > 0) found[""] = singleAnswer;
        return found;
    }

    public static string? MatchQuestion(Dictionary<string, string> answers, string question)
    {
        if (answers.TryGetValue(question, out var exact) && exact.Length > 0) return exact;
        string? best = null;
        var bestScore = 0d;
        foreach (var (asked, answer) in answers)
        {
            if (asked.Length == 0 || answer.Length == 0 || asked.StartsWith("id:", StringComparison.OrdinalIgnoreCase)) continue;
            var score = Questions.QuestionSimilarity(question, asked);
            if (score > bestScore)
            {
                bestScore = score;
                best = answer;
            }
        }
        if (best != null && bestScore >= 0.72) return best;
        return answers.Count == 1 ? answers.Values.First() : null;
    }

    private static JsonNode? SlimCandidate(JsonNode? node)
    {
        if (node is not JsonObject candidate) return node;
        var slim = candidate.DeepClone()!.AsObject();
        if (slim["approvedAnswers"] is JsonArray approved)
            slim["approvedAnswers"] = SlimAnswerArray(approved, 16, 120);
        return slim;
    }

    private static JsonNode? SlimAnswers(JsonNode? node) =>
        node is JsonArray answers ? SlimAnswerArray(answers, 24, 120) : node;

    private static JsonArray SlimAnswerArray(JsonArray source, int take, int maxAnswer)
    {
        var slim = new JsonArray();
        foreach (var node in source.OfType<JsonObject>().Take(take))
        {
            var question = (node["question"].AsString() ?? node["fact"].AsString() ?? "").Trim();
            var answer = Trim((node["answer"].AsString() ?? "").Trim(), maxAnswer);
            if (question.Length == 0 || answer.Length == 0) continue;
            slim.Add(new JsonObject { ["question"] = question, ["answer"] = answer });
        }
        return slim;
    }

    private static JsonNode? SlimJob(JsonNode? node)
    {
        if (node is not JsonObject job) return node;
        return new JsonObject
        {
            ["title"] = job["title"]?.DeepClone(),
            ["company"] = job["company"]?.DeepClone(),
            ["location"] = job["location"]?.DeepClone(),
            ["description"] = Trim(job["description"].AsString() ?? "", 1200),
        };
    }

    private static JsonObject? ExtractObject(string reply)
    {
        var trimmed = reply.Trim();
        try
        {
            if (JsonUtil.ParseNode(trimmed) is JsonObject direct) return direct;
        }
        catch (Exception) { }
        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try { return JsonUtil.ParseNode(trimmed[start..(end + 1)]) as JsonObject; }
        catch (Exception) { return null; }
    }

    private static string Compact(JsonNode? node, int max)
    {
        if (node is null) return "(none)";
        var text = node is JsonValue value ? value.ToString() : node.ToJsonString();
        return string.IsNullOrWhiteSpace(text) ? "(none)" : Trim(text, max);
    }

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static string[] Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(item => item.AsString() ?? "").Where(text => text.Length > 0).ToArray()
            : [];
}
