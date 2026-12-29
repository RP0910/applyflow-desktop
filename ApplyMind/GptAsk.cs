using System.Text;
using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.ApplyMind;

internal static class GptAsk
{
    public const string Task = "application_answer";

    public static string Prompt(JsonObject context, JsonArray questions)
    {
        var text = new StringBuilder();
        text.AppendLine("{\"task\":\"application_answer\"}");
        text.AppendLine("You are answering job-application questions for this candidate so ApplyFlow can keep applying without stopping.");
        text.AppendLine("Use only the candidate facts, resume, job, and already-filled answers below. Do not invent employers, degrees, dates, or legal status.");
        text.AppendLine("If a question lists options, reply with the exact option text from that list. For a multi-select checkbox, you may return several exact options separated by \" | \".");
        text.AppendLine("If a voluntary demographic question has no fact and the list includes Prefer not to say, that option is allowed.");
        text.AppendLine("If a question asks you to describe, explain, or say why, write at least two sentences.");
        text.AppendLine("Return JSON only, with no markdown:");
        text.AppendLine("{\"task\":\"application_answer\",\"answers\":[{\"question\":\"...\",\"answer\":\"...\"}]}");
        text.AppendLine();
        text.AppendLine("CANDIDATE");
        text.AppendLine(Compact(context["candidate"]));
        text.AppendLine();
        text.AppendLine("SAVED ANSWERS");
        text.AppendLine(Compact(context["savedAnswers"]));
        text.AppendLine();
        text.AppendLine("RESUME");
        text.AppendLine(Compact(context["resume"]));
        text.AppendLine();
        text.AppendLine("JOB");
        text.AppendLine(Compact(context["job"]));
        text.AppendLine();
        text.AppendLine("PAGE");
        text.AppendLine(Compact(context["page"]));
        text.AppendLine();
        text.AppendLine("ALREADY FILLED");
        text.AppendLine(Compact(context["filled"]));
        text.AppendLine();
        text.AppendLine("QUESTIONS");
        var n = 1;
        foreach (var node in questions.OfType<JsonObject>())
        {
            var question = (node["question"].AsString() ?? "").Trim();
            if (question.Length == 0) continue;
            text.Append(n++).Append(". Question: ").AppendLine(question);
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
        return text.ToString();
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
                if (question.Length > 0 && answer.Length > 0) found[question] = answer;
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
            if (asked.Length == 0 || answer.Length == 0) continue;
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

    private static string Compact(JsonNode? node)
    {
        if (node is null) return "(none)";
        var text = node is JsonValue value ? value.ToString() : node.ToJsonString();
        return string.IsNullOrWhiteSpace(text) ? "(none)" : Trim(text, 3500);
    }

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static string[] Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(item => item.AsString() ?? "").Where(text => text.Length > 0).ToArray()
            : [];
}
