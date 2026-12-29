using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApplyFlow.Desktop.Host;

namespace ApplyFlow.Desktop.ApplyMind;

internal sealed partial class Service
{
    private static readonly Regex ExplainQuestion = new(
        @"\b(why|explain|describe|tell us about|walk us through|list your|how do you)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public object FindAndTrain(JsonArray fields, JsonObject? context = null)
    {
        lock (_gate)
        {
            SeedCatalogWordings();
            SeedScrapedForms();
            SeedPrivacyConsentAnswers();
            RefreshNormalizedQuestions();
            CloseStaleReviews();
            CleanupUnfitFoundAnswers();
            RegroupPatterns();
            var found = new JsonArray();
            var changed = false;
            foreach (var node in fields)
            {
                if (node is not JsonObject field) continue;
                var query = QueryFromField(field, context);
                query["context"] = ContextFromQuery(query);
                AttachScrapedOptions(query);
                var answer = AnswerUnlocked(query);
                if (string.IsNullOrWhiteSpace(answer)) continue;
                changed |= TrainFoundUnlocked(query, answer);
                found.Add(new JsonObject
                {
                    ["question"] = query["question"]?.DeepClone(),
                    ["answer"] = answer,
                    ["control"] = query["control"]?.DeepClone(),
                });
            }
            var trained = TrainIfNeeded(changed);
            return new { found = found.Count, trained = trained.Ran, version = trained.Model?["version"].AsString(), records = trained.Model?["records"].AsInt() ?? 0 };
        }
    }

    public object FindAndTrainResumeReady()
    {
        lock (_gate)
        {
            SeedCatalogWordings();
            SeedScrapedForms();
            SeedPrivacyConsentAnswers();
            RefreshNormalizedQuestions();
            CloseStaleReviews();
            CleanupUnfitFoundAnswers();
            RegroupPatterns();
            var fields = new JsonArray();
            var applications = 0;
            foreach (var row in Db.Query("SELECT job_key FROM applications WHERE stage IN ('Resume Ready', 'Ready to Apply')"))
            {
                var jobKey = Text(row, "job_key");
                var session = Db.GetSessionObject(jobKey);
                if (session?["fieldProposals"] is not JsonArray proposals || proposals.Count == 0) continue;
                var added = 0;
                foreach (var node in proposals)
                {
                    if (node is not JsonObject field) continue;
                    var status = field["status"].AsString() ?? "";
                    var current = (field["currentValue"].AsString() ?? field["proposedValue"].AsString() ?? "").Trim();
                    var query = QueryFromField(field, new JsonObject { ["jobKey"] = jobKey });
                    query["context"] = ContextFromQuery(query);
                    var unfitCurrent = !IsBlankValue(current) && FitFoundAnswer(query, current) is null;
                    if (!unfitCurrent)
                    {
                        if (status is "filled" or "user-completed" or "skipped" && current.Length > 0) continue;
                        if (!IsBlankValue(current) && status is not ("pending" or "failed" or "")) continue;
                    }
                    var copy = field.DeepClone()!.AsObject();
                    copy["jobKey"] = jobKey;
                    fields.Add(copy);
                    added++;
                }
                if (added > 0) applications++;
            }
            var result = FindAndTrainUnlocked(fields);
            return new
            {
                applications,
                found = result.Found,
                trained = result.Trained,
                version = result.Version,
                records = result.Records,
            };
        }
    }

    private (int Found, bool Trained, string? Version, int Records) FindAndTrainUnlocked(JsonArray fields)
    {
        var found = 0;
        var changed = false;
        foreach (var node in fields)
        {
            if (node is not JsonObject field) continue;
            var context = field["jobKey"].AsString() is { Length: > 0 } jobKey ? new JsonObject { ["jobKey"] = jobKey } : null;
            var query = QueryFromField(field, context);
            query["context"] = ContextFromQuery(query);
            AttachScrapedOptions(query);
            var answer = AnswerUnlocked(query);
            if (string.IsNullOrWhiteSpace(answer)) continue;
            if (TrainFoundUnlocked(query, answer)) changed = true;
            found++;
        }
        var trained = TrainIfNeeded(changed);
        return (found, trained.Ran, trained.Model?["version"].AsString(), trained.Model?["records"].AsInt() ?? 0);
    }

    private string? FindUnlocked(JsonObject query)
    {
        var question = (query["question"].AsString() ?? "").Trim();
        var control = query["control"].AsString() ?? "text";
        var options = Strings(query["options"]);
        if (question.Length == 0) return null;
        var fieldContext = query["fieldContext"].AsString() ?? "";
        if (FormScrape.IsLegal(question, options, fieldContext) && !FormScrape.IsPrivacyConsent(question, fieldContext)) return null;
        if (SkipLearnLabel(question)) return null;
        var sensitive = query["sensitive"].AsString() ?? "";
        if (sensitive is "legal_consent" && !FormScrape.IsPrivacyConsent(question, fieldContext)) return null;
        var context = ContextFromQuery(query);
        query["context"] = context;
        string? Take(string? answer) => FitFoundAnswer(query, answer);

        if (AsksForHistoryField(query))
            return Take(FindHistoryAnswer(query));

        if (AsksForLanguageLevel(query))
            return Take(FindLanguageLevelAnswer(query));

        if (AsksForRemoteWorkStates(question))
            return Take(MainlandUsStates);

        var eeo = Take(FindEeoAnswer(question, control, options));
        if (!string.IsNullOrWhiteSpace(eeo)) return eeo;
        if (sensitive is "demographic" or "gender" or "race" or "sexual_orientation") return null;

        var privacy = Take(FindPrivacyConsentAnswer(question, control, options, fieldContext));
        if (!string.IsNullOrWhiteSpace(privacy)) return privacy;

        if (AsksForWorkAuthStatus(question))
        {
            var status = Take(FindWorkAuthStatus(options, control));
            if (!string.IsNullOrWhiteSpace(status)) return status;
        }

        if (AsksForWorkAuthYesNo(question))
        {
            var authorized = FindFactOrSaved("work_authorization.US", "Are you legally authorized to work in the United States?");
            var mapped = Take(Questions.UnambiguousControlValue(control, options, authorized ?? "") ?? authorized);
            if (!string.IsNullOrWhiteSpace(mapped)) return mapped;
        }

        if (AsksForSponsorship(question))
        {
            var sponsorship = FindFactOrSaved("sponsorship.US", "Will you now or in the future require visa sponsorship for employment?");
            var mapped = Take(Questions.UnambiguousControlValue(control, options, sponsorship ?? "") ?? sponsorship);
            if (!string.IsNullOrWhiteSpace(mapped)) return mapped;
        }

        if (AsksForResidenceChoice(question))
        {
            var residence = Take(FindResidenceAnswer(question, control, options));
            if (!string.IsNullOrWhiteSpace(residence)) return residence;
        }

        if (AsksForSanctionsChoice(question))
        {
            var sanctions = Take(FindSanctionsAnswer(question, control, options));
            if (!string.IsNullOrWhiteSpace(sanctions)) return sanctions;
        }

        if (question.Contains("address (line 2)", StringComparison.OrdinalIgnoreCase) || question.Contains("address line 2", StringComparison.OrdinalIgnoreCase))
            return Take(Db.GetProfileObject()?["addressLine2"].AsString()?.Trim());

        var years = Take(FindYearsAnswer(question, control, options, context));
        if (!string.IsNullOrWhiteSpace(years)) return years;

        if (ExplainQuestion.IsMatch(question))
        {
            var fromDocs = Take(FindDocumentAnswer(question, context));
            if (!string.IsNullOrWhiteSpace(fromDocs)) return fromDocs;
        }

        var skill = Take(FindSkillAnswer(question, control, options, context));
        if (!string.IsNullOrWhiteSpace(skill)) return skill;

        var choice = Take(FindResumeChoice(question, control, options, context));
        if (!string.IsNullOrWhiteSpace(choice)) return choice;

        var catalog = Take(FindCatalogAnswer(question, control, options));
        if (!string.IsNullOrWhiteSpace(catalog)) return catalog;

        var profile = Take(FindProfileAnswer(question, control, options));
        if (!string.IsNullOrWhiteSpace(profile)) return profile;

        var place = Take(FindLocationChoice(question, control, options));
        if (!string.IsNullOrWhiteSpace(place)) return place;

        var timezone = Take(FindTimezoneAnswer(question, control, options));
        if (!string.IsNullOrWhiteSpace(timezone)) return timezone;

        if (IsProfileContactQuestion(question) || AsksForLocation(question)
            || question.Contains("linkedin", StringComparison.OrdinalIgnoreCase)
            || question.Contains("github", StringComparison.OrdinalIgnoreCase))
            return null;
        var previous = Take(FindPreviousProposal(question, control, options));
        if (!string.IsNullOrWhiteSpace(previous)) return previous;
        return null;
    }

    private bool TrainFoundUnlocked(JsonObject query, string answer)
    {
        var question = (query["question"].AsString() ?? "").Trim();
        if (question.Length == 0 || answer.Trim().Length == 0) return false;
        if (AsksForHistoryField(query)) return false;
        if (FormScrape.IsLegal(question, Strings(query["options"]), query["fieldContext"].AsString()) && !FormScrape.IsPrivacyConsent(question, query["fieldContext"].AsString())) return false;
        var control = ControlOf(query["control"].AsString());
        var catalog = Catalog.Match(question) ?? Catalog.MatchLoose(question);
        var item = new JsonObject
        {
            ["question"] = question,
            ["answer"] = answer.Trim(),
            ["control"] = control,
            ["category"] = catalog?.Id ?? "general",
            ["options"] = query["options"]?.DeepClone() ?? new JsonArray(),
            ["longForm"] = control == "textarea" || answer.Trim().Length > 280 || ExplainQuestion.IsMatch(question),
            ["jobTitle"] = query["context"]?["jobTitle"]?.DeepClone(),
            ["company"] = query["context"]?["company"]?.DeepClone(),
            ["platform"] = query["context"]?["platform"]?.DeepClone(),
        };
        if (item["longForm"].AsBool() == true)
            return LearnLongForm(item, question, answer.Trim(), JsonUtil.Now(), "accepted");
        return AcceptFills([item], JsonUtil.Now()) > 0;
    }

    private static JsonObject QueryFromField(JsonObject field, JsonObject? context)
    {
        var query = new JsonObject
        {
            ["question"] = field["label"].AsString() ?? field["question"].AsString() ?? "",
            ["control"] = field["control"].AsString() ?? "text",
            ["options"] = field["options"]?.DeepClone() ?? new JsonArray(),
            ["sensitive"] = field["sensitive"].AsString() ?? "",
            ["fieldContext"] = field["context"].AsString() ?? "",
        };
        var jobKey = field["jobKey"].AsString() ?? context?["jobKey"].AsString();
        if (!string.IsNullOrWhiteSpace(jobKey)) query["jobKey"] = jobKey;
        if (context != null) query["context"] = context.DeepClone();
        AttachScrapedOptions(query);
        return query;
    }

    private static void AttachScrapedOptions(JsonObject query)
    {
        if (Strings(query["options"]).Length > 0) return;
        var question = (query["question"].AsString() ?? "").Trim();
        if (question.Length == 0) return;
        var normalized = Questions.Canonicalize(question).Trim();
        var scraped = FormScrape.Load().FirstOrDefault(f => Questions.Canonicalize(f.Question).Trim() == normalized && f.Options.Length > 0);
        if (scraped is null) return;
        query["options"] = new JsonArray(scraped.Options.Select(o => JsonValue.Create(o)).ToArray());
        if (string.IsNullOrWhiteSpace(query["control"].AsString()) || query["control"].AsString() == "text")
            query["control"] = scraped.Control;
    }

    private JsonObject ContextFromQuery(JsonObject query)
    {
        var context = query["context"] as JsonObject ?? new JsonObject();
        var jobKey = query["jobKey"].AsString() ?? context["jobKey"].AsString();
        if (string.IsNullOrWhiteSpace(jobKey)) return context;
        var session = Db.GetSessionObject(jobKey);
        if (session is null) return context;
        context["jobKey"] = jobKey;
        context["jobTitle"] = session["job"]?["title"]?.DeepClone() ?? context["jobTitle"]?.DeepClone();
        context["company"] = session["job"]?["company"]?.DeepClone() ?? context["company"]?.DeepClone();
        context["platform"] = session["job"]?["platform"]?.DeepClone() ?? context["platform"]?.DeepClone();
        context["scope"] = "job";
        context["resume"] = session["resume"]?.DeepClone();
        context["coverLetter"] = session["coverLetter"]?["text"]?.DeepClone() ?? session["coverLetter"]?.DeepClone();
        return context;
    }

    private string? FindWorkAuthStatus(string[] options, string control)
    {
        var profile = Db.GetProfileObject();
        var note = profile?["workAuthorizationNote"].AsString()?.Trim();
        if (!string.IsNullOrWhiteSpace(note) && !IsYesNo(note))
            return Questions.UnambiguousControlValue(control, options, note) ?? note;

        var key = Dek();
        foreach (var status in new[] { "verified", "accepted" })
        {
            foreach (var r in Db.Query("SELECT original_question, answer_blob FROM applymind_records WHERE deleted_at IS NULL AND status = $s", ("$s", status)))
            {
                var question = Text(r, "original_question");
                if (!AsksForWorkAuthStatus(question) && !question.Contains("citizen", StringComparison.OrdinalIgnoreCase)) continue;
                var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
                if (answer.Length == 0 || IsYesNo(answer)) continue;
                return Questions.UnambiguousControlValue(control, options, answer) ?? answer;
            }
        }
        return null;
    }

    private string? FindProfileAnswer(string question, string control, string[] options)
    {
        var profile = Db.GetProfileObject();
        if (profile is null) return null;
        string? value = null;
        if (AsksForWorkAuthStatus(question) || AsksForSponsorship(question) || AsksForResidenceChoice(question)) return null;
        if (AsksForEmail(question))
            value = profile["email"].AsString();
        else if (AsksForPhone(question))
            value = profile["phone"].AsString();
        else if (AsksForCountryPhoneCode(question))
            value = CountryPhoneCode(profile);
        else if (AsksForFullName(question))
            value = profile["fullName"].AsString();
        else if (AsksForLocation(question))
            value = FirstNonEmpty(profile["location"].AsString(), JoinLocation(profile));
        else if (AsksForCountry(question))
            value = profile["country"].AsString();
        else if (AsksForHomeState(question))
            value = profile["state"].AsString();
        else if (AsksForHomeCity(question))
            value = profile["city"].AsString();
        else if (AsksForPostalCode(question))
            value = profile["postalCode"].AsString();
        else if (AsksForStreet(question))
            value = FirstNonEmpty(profile["streetAddress"].AsString(), profile["addressLine1"].AsString());
        else if (question.Contains("linkedin", StringComparison.OrdinalIgnoreCase))
            value = profile["linkedinUrl"].AsString();
        else if (question.Contains("github", StringComparison.OrdinalIgnoreCase))
            value = profile["githubUrl"].AsString();
        else if (Catalog.MatchLoose(question)?.Id == "salary_expectation")
            value = profile["salaryPreference"].AsString();
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Questions.UnambiguousControlValue(control, options, value.Trim()) ?? value.Trim();
    }

    private string? FindPreviousProposal(string question, string control, string[] options)
    {
        string? best = null;
        var bestScore = 0d;
        foreach (var row in Db.Query("SELECT data FROM sessions"))
        {
            if (JsonUtil.ParseNode(row["data"]?.ToString()) is not JsonObject session) continue;
            if (session["fieldProposals"] is not JsonArray proposals) continue;
            foreach (var node in proposals)
            {
                if (node is not JsonObject field) continue;
                var label = (field["label"].AsString() ?? "").Trim();
                var answer = (field["proposedValue"].AsString() ?? field["currentValue"].AsString() ?? "").Trim();
                if (label.Length == 0 || IsBlankValue(answer)) continue;
                if (AsksForWorkAuthStatus(question) && IsYesNo(answer)) continue;
                var similarity = Questions.QuestionSimilarity(question, label);
                if (similarity < 0.86) continue;
                if (best is null || similarity > bestScore)
                {
                    best = answer;
                    bestScore = similarity;
                }
            }
        }
        return string.IsNullOrWhiteSpace(best) ? null : Questions.UnambiguousControlValue(control, options, best) ?? best;
    }

    private string? FindDocumentAnswer(string question, JsonObject context)
    {
        var why = Regex.IsMatch(question, @"\bwhy\b", RegexOptions.IgnoreCase) &&
                  Regex.IsMatch(question, @"\b(apply|applying|interest|interested|join|role|company|position|here|us|motivat)", RegexOptions.IgnoreCase);
        var letter = context["coverLetter"].AsString()?.Trim();
        if (why && !string.IsNullOrWhiteSpace(letter)) return letter;

        if (AsksForPublications(question) && !ResumeMentionsPublications(context["resume"] as JsonObject))
            return null;
        var snippets = ResumeSnippets(context["resume"] as JsonObject);
        if (snippets.Count == 0) return null;
        var keys = QuestionKeys(question);
        if (keys.Count == 0) return null;
        var ranked = snippets
            .Select(text => (text, score: keys.Count(k => text.Contains(k, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .ThenByDescending(x => x.text.Length)
            .Take(3)
            .ToList();
        if (ranked.Count == 0 || ranked[0].score < 1) return null;
        if (ranked[0].score == 1 && keys.Count >= 4 && ranked.Count == 1) return null;
        var lines = ranked.Select(x => x.text.Trim().TrimEnd('.')).Where(x => x.Length > 0).ToList();
        if (lines.Count == 0) return null;
        return "I have hands-on experience that matches this question. " + string.Join(" ", lines.Select(x => x.EndsWith('.') ? x : x + "."));
    }

    private string? FindSkillAnswer(string question, string control, string[] options, JsonObject context)
    {
        var skills = ResumeSkills(context["resume"] as JsonObject);
        if (skills.Count == 0) return null;
        if (ExplainQuestion.IsMatch(question) || control == "textarea") return null;
        var asksSkill = Regex.IsMatch(question, @"\b(proficient|experience|worked with|used|know)\b", RegexOptions.IgnoreCase);
        if (!asksSkill && control is not ("checkbox" or "radio" or "select" or "combobox")) return null;
        var hit = skills.FirstOrDefault(skill => skill.Length > 1 && ContainsSkill(question, skill));
        if (hit is null) return null;
        if (LooksYesNoQuestion(question) || AsksForYears(question) || control is "checkbox" or "radio" || options.Any(o => o.Equals("Yes", StringComparison.OrdinalIgnoreCase)))
            return Questions.UnambiguousControlValue(control, options, "Yes") ?? "Yes";
        if (options.Length > 0) return Questions.UnambiguousControlValue(control, options, hit);
        return hit;
    }

    private string? FindPrivacyConsentAnswer(string question, string control, string[] options, string fieldContext = "")
    {
        if (!FormScrape.IsPrivacyConsent(question, fieldContext)) return null;
        var saved = FindSavedAnswer("I agree to the privacy policy / data processing terms")
            ?? FindSavedAnswer(question);
        var wanted = string.IsNullOrWhiteSpace(saved) ? "checked" : saved;
        return Questions.UnambiguousControlValue(control, options, wanted)
            ?? Questions.UnambiguousControlValue(control, options, "Yes")
            ?? Questions.UnambiguousControlValue(control, options, "I agree")
            ?? (control is "checkbox" || options.Length == 0 ? "checked" : null);
    }

    private string? FindCatalogAnswer(string question, string control, string[] options)
    {
        if (AsksForWorkAuthStatus(question) || AsksForSponsorship(question)) return null;
        var catalog = Catalog.Match(question) ?? Catalog.MatchLoose(question) ?? CatalogFromKeywords(question);
        if (catalog is null) return null;
        if (catalog.Id is "gender" or "race" or "veteran" or "disability" or "pronouns" or "sexual_orientation" or "export_control" or "truthful" or "sms_consent" or "background_check" or "criminal")
            return null;
        var saved = FindSavedAnswer(catalog.Prompt);
        if (string.IsNullOrWhiteSpace(saved))
        {
            var factKey = Plan.FactKeyForCatalog(catalog.Id);
            if (factKey is { Length: > 0 })
            {
                var blob = Db.Scalar("SELECT value_blob FROM applymind_facts WHERE fact_key = $k", ("$k", factKey))?.ToString();
                if (!string.IsNullOrEmpty(blob)) saved = Crypto.OpenText(Dek(), blob).Trim();
            }
        }
        if (string.IsNullOrWhiteSpace(saved) && catalog.Id == "privacy_consent") saved = "checked";
        if (string.IsNullOrWhiteSpace(saved)) return null;
        if (catalog.Id is "years_total" or "years_relevant")
            return MapYearsToOptions(saved, options) ?? (options.Length == 0 ? saved : Questions.UnambiguousControlValue(control, options, saved));
        return Questions.UnambiguousControlValue(control, options, saved) ?? (options.Length == 0 ? saved : null);
    }

    private string? FindYearsAnswer(string question, string control, string[] options, JsonObject context)
    {
        if (!AsksForYears(question) && !Regex.IsMatch(question, @"\b(minimum|at least)\b.+\byears\b", RegexOptions.IgnoreCase))
            return null;
        var years = KnownYears(context["resume"] as JsonObject);
        if (years is null) return null;
        var needed = Regex.Match(question, @"\b(?:minimum(?: of)?|at least)\s+(\d+)\s+years\b", RegexOptions.IgnoreCase);
        if (needed.Success || LooksYesNoQuestion(question) || options.Any(o => o.Equals("Yes", StringComparison.OrdinalIgnoreCase)))
        {
            var min = needed.Success ? int.Parse(needed.Groups[1].Value) : 0;
            var answer = years >= min ? "Yes" : "No";
            return Questions.UnambiguousControlValue(control, options, answer) ?? answer;
        }
        return MapYearsToOptions(years.Value.ToString(), options) ?? (options.Length == 0 ? years.Value.ToString() : null);
    }

    private string? FindLocationChoice(string question, string control, string[] options)
    {
        if (control is not ("checkbox" or "radio" or "select" or "combobox")) return null;
        if (!LooksLikePlace(question) && !options.Any(LooksLikePlace)) return null;
        var profile = Db.GetProfileObject();
        var place = FirstNonEmpty(profile?["location"].AsString(), JoinLocation(profile ?? new JsonObject()), profile?["city"].AsString(), profile?["state"].AsString());
        if (string.IsNullOrWhiteSpace(place)) return null;
        if (options.Length > 0)
        {
            var match = options.FirstOrDefault(o => PlaceMatches(place, o));
            if (match != null) return match;
            if (LooksYesNoQuestion(question) || control is "checkbox" or "radio")
                return Questions.UnambiguousControlValue(control, options, PlaceMatches(place, question) ? "Yes" : "No") ?? (PlaceMatches(place, question) ? "Yes" : "No");
            if (AsksForGeocodeCity(question)) return null;
            var other = options.FirstOrDefault(o => o.Contains("other", StringComparison.OrdinalIgnoreCase) && o.Contains("us", StringComparison.OrdinalIgnoreCase));
            return other;
        }
        if (control == "checkbox")
            return PlaceMatches(place, question) ? "Yes" : "No";
        return null;
    }

    private string? FindTimezoneAnswer(string question, string control, string[] options)
    {
        if (!question.Contains("Mountain Time", StringComparison.OrdinalIgnoreCase) || !question.Contains("Eastern European", StringComparison.OrdinalIgnoreCase))
            return null;
        var profile = Db.GetProfileObject();
        var place = FirstNonEmpty(profile?["location"].AsString(), JoinLocation(profile ?? new JsonObject()), profile?["state"].AsString(), profile?["country"].AsString());
        if (string.IsNullOrWhiteSpace(place)) return null;
        var text = place.ToLowerInvariant();
        var easternOrCentral = text.Contains("united states") || text.Contains("florida") || text.Contains(" fl") || text.Contains("new york") || text.Contains("georgia") || text.Contains("texas") || text.Contains("illinois");
        if (!easternOrCentral) return null;
        return Questions.UnambiguousControlValue(control, options, "Yes") ?? "Yes";
    }

    private string? FindResumeChoice(string question, string control, string[] options, JsonObject context)
    {
        var resume = context["resume"] as JsonObject;
        var blob = resume?.ToJsonString() ?? "";
        if (blob.Length == 0) return null;
        if (question.Contains("agile", StringComparison.OrdinalIgnoreCase) && blob.Contains("agile", StringComparison.OrdinalIgnoreCase))
            return Questions.UnambiguousControlValue(control, options, "Yes") ?? "Yes";
        if ((question.Contains("LLM", StringComparison.OrdinalIgnoreCase) || question.Contains("large language", StringComparison.OrdinalIgnoreCase))
            && (blob.Contains("llm", StringComparison.OrdinalIgnoreCase) || blob.Contains("large language", StringComparison.OrdinalIgnoreCase))
            && (LooksYesNoQuestion(question) || control is "checkbox" or "radio"))
            return Questions.UnambiguousControlValue(control, options, "Yes") ?? "Yes";
        if (question.Contains("RAG", StringComparison.OrdinalIgnoreCase) && blob.Contains("rag", StringComparison.OrdinalIgnoreCase) && control is "checkbox" or "radio")
            return Questions.UnambiguousControlValue(control, options, "Yes") ?? "Yes";
        if ((question.Contains("pharmaceutical", StringComparison.OrdinalIgnoreCase) || question.Contains("pharma", StringComparison.OrdinalIgnoreCase))
            && (blob.Contains("pharma", StringComparison.OrdinalIgnoreCase) || blob.Contains("clinical", StringComparison.OrdinalIgnoreCase) || blob.Contains("healthcare", StringComparison.OrdinalIgnoreCase)))
            return Questions.UnambiguousControlValue(control, options, "Yes") ?? "Yes";
        if (question.Contains("linux", StringComparison.OrdinalIgnoreCase) && blob.Contains("linux", StringComparison.OrdinalIgnoreCase) && options.Length > 0)
        {
            var experienced = options.FirstOrDefault(o => o.Contains("exper", StringComparison.OrdinalIgnoreCase) || o.Contains("experienced", StringComparison.OrdinalIgnoreCase));
            return experienced ?? options.FirstOrDefault(o => o.Contains("intermediate", StringComparison.OrdinalIgnoreCase));
        }
        if (options.Length == 0) return null;
        var productionAi = blob.Contains("production", StringComparison.OrdinalIgnoreCase) && (blob.Contains("generative", StringComparison.OrdinalIgnoreCase) || blob.Contains("prompt", StringComparison.OrdinalIgnoreCase) || blob.Contains("llm", StringComparison.OrdinalIgnoreCase));
        if (question.Contains("generative AI", StringComparison.OrdinalIgnoreCase) || question.Contains("prompt engineering", StringComparison.OrdinalIgnoreCase))
        {
            var best = productionAi
                ? options.FirstOrDefault(o => o.Contains("production", StringComparison.OrdinalIgnoreCase))
                : options.FirstOrDefault(o => o.Contains("hands-on", StringComparison.OrdinalIgnoreCase) || o.Contains("experiment", StringComparison.OrdinalIgnoreCase));
            if (best != null) return best;
        }
        if (question.Contains("AWS", StringComparison.OrdinalIgnoreCase) || question.Contains("cloud infra", StringComparison.OrdinalIgnoreCase))
        {
            var strong = blob.Contains("architect", StringComparison.OrdinalIgnoreCase) && blob.Contains("aws", StringComparison.OrdinalIgnoreCase)
                && (blob.Contains("ownership", StringComparison.OrdinalIgnoreCase) || blob.Contains("networking", StringComparison.OrdinalIgnoreCase));
            var handsOn = blob.Contains("aws", StringComparison.OrdinalIgnoreCase) || blob.Contains("ec2", StringComparison.OrdinalIgnoreCase) || blob.Contains("s3", StringComparison.OrdinalIgnoreCase);
            var best = strong
                ? options.FirstOrDefault(o => o.Contains("architected", StringComparison.OrdinalIgnoreCase) || o.Contains("full ownership", StringComparison.OrdinalIgnoreCase))
                : handsOn
                    ? options.FirstOrDefault(o => o.Contains("built and deployed", StringComparison.OrdinalIgnoreCase) || o.Contains("hands-on", StringComparison.OrdinalIgnoreCase))
                    : null;
            if (best != null) return best;
        }
        if (control == "checkbox")
        {
            var keys = Questions.QuestionWords(question).Where(w => w.Length > 2).ToList();
            if (keys.Count > 0 && keys.Count(k => blob.Contains(k, StringComparison.OrdinalIgnoreCase)) >= Math.Min(2, keys.Count))
                return "Yes";
        }
        return null;
    }

    private string? FindFactOrSaved(string factKey, string prompt)
    {
        var saved = FindSavedAnswer(prompt);
        if (!string.IsNullOrWhiteSpace(saved)) return saved;
        var blob = Db.Scalar("SELECT value_blob FROM applymind_facts WHERE fact_key = $k", ("$k", factKey))?.ToString();
        return string.IsNullOrEmpty(blob) ? null : Crypto.OpenText(Dek(), blob).Trim();
    }

    private string? FindEeoAnswer(string question, string control, string[] options)
    {
        var catalog = Catalog.Match(question) ?? Catalog.MatchLoose(question) ?? Catalog.MatchPattern(question);
        if (catalog?.Id is not ("gender" or "race" or "veteran" or "disability")) return null;
        var factKey = Plan.FactKeyForCatalog(catalog.Id);
        var saved = !string.IsNullOrWhiteSpace(factKey) ? FindFactOrSaved(factKey, catalog.Prompt) : FindSavedAnswer(catalog.Prompt);
        if (catalog.Id == "veteran")
        {
            var notVeteran = FindSavedAnswer("Veteran") ?? FindSavedAnswer("Please select if your veteran status if applicable I AM NOT A VETERAN");
            if (!string.IsNullOrWhiteSpace(notVeteran) && (options.Length == 0 || Questions.UnambiguousControlValue(control, options, notVeteran) != null))
                saved = notVeteran;
        }
        if (string.IsNullOrWhiteSpace(saved)) return null;
        return Questions.UnambiguousControlValue(control, options, saved) ?? saved;
    }

    private int? KnownYears(JsonObject? resume)
    {
        var saved = FindSavedAnswer("How many years of professional experience do you have?");
        if (int.TryParse(saved, out var savedYears) && savedYears > 0) return savedYears;
        var blob = resume?.ToJsonString() ?? "";
        var years = Regex.Matches(blob, @"(\d+)\+?\s*years", RegexOptions.IgnoreCase)
            .Select(m => int.TryParse(m.Groups[1].Value, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
        return years > 0 ? years : null;
    }

    private static string? MapYearsToOptions(string saved, string[] options)
    {
        if (options.Length == 0) return saved;
        var mapped = Questions.UnambiguousControlValue("combobox", options, saved);
        if (!string.IsNullOrWhiteSpace(mapped)) return mapped;
        if (!int.TryParse(Regex.Match(saved, @"\d+").Value, out var years)) return null;
        foreach (var option in options)
        {
            var nums = Regex.Matches(option, @"\d+").Select(m => int.Parse(m.Value)).ToList();
            if (nums.Count == 1 && option.Contains('+') && years >= nums[0]) return option;
            if (nums.Count >= 2 && years >= nums[0] && years <= nums[1]) return option;
        }
        return null;
    }

    private static bool KeepsNestedHearAbout(string question, string[] options, string answer)
    {
        var text = question.ToLowerInvariant();
        if (!(text.Contains("hear") || text.Contains("how did you find") || text.Contains("source"))) return false;
        if (string.IsNullOrWhiteSpace(answer) || options.Length == 0) return false;
        var folders = options.Any(o => o.Trim().Equals("Job Board", StringComparison.OrdinalIgnoreCase))
            && options.Any(o => o.Contains("Career Websites", StringComparison.OrdinalIgnoreCase)
                || o.Contains("Employee Referral", StringComparison.OrdinalIgnoreCase)
                || o.Contains("Recruiting Events", StringComparison.OrdinalIgnoreCase));
        if (!folders) return false;
        return !options.Any(o => o.Trim().Equals(answer.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static CatalogQuestion? CatalogFromKeywords(string question)
    {
        var text = question.ToLowerInvariant();
        if ((text.Contains("relative") || text.Contains("family member")) && (text.Contains("employ") || text.Contains("work")))
            return Catalog.Find("relative");
        if (text.Contains("travel")) return Catalog.Find("travel");
        if (text.Contains("worked at") || text.Contains("previously worked") || text.Contains("ever worked") || text.Contains("former employee"))
            return Catalog.Find("previous_employee");
        if (AsksForYears(question)) return Catalog.Find("years_total");
        if (text.Contains("how did you find") || text.Contains("how did you hear") || text.Contains("source details"))
            return Catalog.Find("hear_about");
        return null;
    }

    private void CleanupUnfitFoundAnswers()
    {
        var now = JsonUtil.Now();
        var key = Dek();
        foreach (var r in Db.Query("SELECT id, original_question, answer_blob, control, options_json FROM applymind_records WHERE deleted_at IS NULL"))
        {
            var question = Text(r, "original_question");
            var answer = Crypto.OpenJson<string>(key, Text(r, "answer_blob")).Trim();
            if (question.Length == 0 || answer.Length == 0) continue;
            var query = new JsonObject
            {
                ["question"] = question,
                ["control"] = Text(r, "control"),
                ["options"] = JsonUtil.ParseNode(Text(r, "options_json")) ?? new JsonArray(),
            };
            AttachScrapedOptions(query);
            var unfit = FitFoundAnswer(query, answer) is null && (
                AsksForWorkAuthStatus(question)
                || AsksForGeocodeCity(question)
                || LooksLikeLocationValue(answer)
                || LooksYesNoQuestion(question)
                || AsksForYears(question)
                || question.Contains("unable to relocate", StringComparison.OrdinalIgnoreCase)
                || question.Contains("three factors", StringComparison.OrdinalIgnoreCase)
                || question.Contains("non-compete", StringComparison.OrdinalIgnoreCase)
                || question.Contains("NYC metro", StringComparison.OrdinalIgnoreCase)
                || AsksForCountry(question)
                || AsksForHomeState(question)
                || AsksForLanguageLevel(query)
                || AsksForRemoteWorkStates(question)
                || Questions.Canonicalize(question).Trim() is "role description" or "job title" or "company" or "company name"
                || ExplainQuestion.IsMatch(question)
                || Strings(query["options"]).Length > 0);
            if (!unfit) continue;
            Db.Exec("UPDATE applymind_records SET deleted_at = $t, updated_at = $t WHERE id = $id", ("$t", now), ("$id", Text(r, "id")));
        }
    }

    private static List<string> ResumeSnippets(JsonObject? resume)
    {
        var items = new List<string>();
        if (resume is null) return items;
        if (resume["summary"].AsString() is { Length: > 0 } summary) items.Add(summary.Trim());
        if (resume["experience"] is JsonArray experience)
        {
            foreach (var node in experience.OfType<JsonObject>())
            {
                if (node["role_description"].AsString() is { Length: > 0 } role) items.Add(role.Trim());
                if (node["bullets"] is JsonArray bullets)
                    foreach (var bullet in bullets)
                        if (bullet.AsString() is { Length: > 20 } text) items.Add(text.Trim());
            }
        }
        return items;
    }

    private static List<string> ResumeSkills(JsonObject? resume)
    {
        var skills = new List<string>();
        if (resume?["skills"] is JsonArray list)
            foreach (var skill in list)
                if (skill.AsString() is { Length: > 1 } text) skills.Add(text.Trim());
        if (resume?["skillGroups"] is JsonArray groups)
        {
            foreach (var group in groups.OfType<JsonObject>())
            {
                if (group["skills"] is JsonArray nested)
                    foreach (var skill in nested)
                        if (skill.AsString() is { Length: > 1 } text) skills.Add(text.Trim());
            }
        }
        return skills.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> QuestionKeys(string question)
    {
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "please", "explain", "describe", "your", "experience", "hands", "with", "have", "this", "that", "from", "into",
            "using", "including", "similar", "frameworks", "other", "about", "what", "when", "where", "which", "would",
        };
        return Questions.QuestionWords(question)
            .Where(w => w.Length > 2 && !stop.Contains(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? JoinLocation(JsonObject profile)
    {
        var parts = new[] { profile["city"].AsString(), profile["state"].AsString(), profile["country"].AsString() }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim());
        var joined = string.Join(", ", parts);
        return joined.Length == 0 ? null : joined;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static bool IsYesNo(string value) =>
        value.Equals("yes", StringComparison.OrdinalIgnoreCase) || value.Equals("no", StringComparison.OrdinalIgnoreCase);

    private static int RequiredSelections(string question)
    {
        var match = Regex.Match(question, @"\b(?:select|choose|pick)(?:\s+the)?\s+(one|two|three|four|five|\d+)\b", RegexOptions.IgnoreCase);
        if (!match.Success) return 0;
        return match.Groups[1].Value.ToLowerInvariant() switch
        {
            "one" => 1,
            "two" => 2,
            "three" => 3,
            "four" => 4,
            "five" => 5,
            _ => int.TryParse(match.Groups[1].Value, out var n) ? n : 0,
        };
    }

    private static List<string> MatchSelections(string[] options, string answer)
    {
        var picked = new List<string>();
        var parts = answer.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1) parts = [answer.Trim()];
        foreach (var part in parts)
        {
            var hit = Questions.UnambiguousControlValue("checkbox", options, part);
            if (!string.IsNullOrWhiteSpace(hit) && !picked.Contains(hit, StringComparer.OrdinalIgnoreCase))
                picked.Add(hit);
        }
        if (picked.Count > 0) return picked;
        foreach (var option in options.OrderByDescending(o => o.Length))
        {
            if (answer.Contains(option, StringComparison.OrdinalIgnoreCase) && !picked.Contains(option, StringComparer.OrdinalIgnoreCase))
                picked.Add(option);
        }
        return picked;
    }

    private string? FitFoundAnswer(JsonObject query, string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer) || IsBlankValue(answer)) return null;
        var question = query["question"].AsString() ?? "";
        if (AsksForSpokenLanguage(question))
        {
            var languageOptions = Strings(query["options"]);
            var english = languageOptions.FirstOrDefault(option => option.Equals("English", StringComparison.OrdinalIgnoreCase)
                || option.StartsWith("English", StringComparison.OrdinalIgnoreCase));
            if (english is not null && answer.Contains("English", StringComparison.OrdinalIgnoreCase))
                return english;
        }
        var control = query["control"].AsString() ?? "text";
        var options = Strings(query["options"]);
        if (FormScrape.IsPrivacyConsent(question, query["fieldContext"].AsString()))
        {
            var wanted = answer.Trim();
            if (wanted.Equals("checked", StringComparison.OrdinalIgnoreCase) || wanted.Equals("check", StringComparison.OrdinalIgnoreCase)
                || wanted.Equals("i agree", StringComparison.OrdinalIgnoreCase) || wanted.Equals("agree", StringComparison.OrdinalIgnoreCase)
                || IsYesNo(wanted) || wanted.StartsWith("Yes", StringComparison.OrdinalIgnoreCase))
                return control is "checkbox" || options.Length == 0 ? "checked" : Questions.UnambiguousControlValue(control, options, "Yes") ?? "Yes";
        }
        if (AsksForHistoryField(query))
        {
            var wanted = FindHistoryAnswer(query);
            if (string.IsNullOrWhiteSpace(wanted)) return null;
            return HistoryValueFits(question, answer, wanted) ? wanted : null;
        }
        var historyOnly = Questions.Canonicalize(question).Trim();
        if (historyOnly is "role description" or "job title" or "company" or "company name" or "employer") return null;
        if (SkipLearnLabel(question) && !AsksForLocation(question)) return null;
        if (AsksForWorkAuthStatus(question) && IsYesNo(answer)) return null;
        if ((question.Contains("address (line 2)", StringComparison.OrdinalIgnoreCase) || question.Contains("address line 2", StringComparison.OrdinalIgnoreCase))
            && string.IsNullOrWhiteSpace(Db.GetProfileObject()?["addressLine2"].AsString()))
            return null;
        if (ExplainQuestion.IsMatch(question) && answer.Length < 80)
            return null;
        if (AsksForLanguageLevel(query))
        {
            if (IsBeginnerLanguageLevel(answer)) return null;
            var level = FindLanguageLevelAnswer(query);
            return string.IsNullOrWhiteSpace(level) ? null : level;
        }
        if (AsksForRemoteWorkStates(question))
            return MainlandStatesFit(answer) ? MainlandUsStates : null;
        if (!AsksForHistoryField(query) && !ExplainQuestion.IsMatch(question) && !AsksForRemoteWorkStates(question) && (answer.Length > 280 || answer.StartsWith("I have hands-on experience that matches this question", StringComparison.OrdinalIgnoreCase)))
            return null;
        if (AsksForPublications(question) && !ResumeMentionsPublications(query["context"]?["resume"] as JsonObject) && answer.Contains("hands-on experience", StringComparison.OrdinalIgnoreCase))
            return null;
        if (AsksForSponsorship(question) && !IsYesNo(answer) && !answer.Contains("sponsor", StringComparison.OrdinalIgnoreCase) && !answer.Contains("visa", StringComparison.OrdinalIgnoreCase))
            return null;
        if (AsksForResidenceChoice(question) && !IsYesNo(answer))
            return null;
        if (AsksForCountry(question))
        {
            var profileCountry = Db.GetProfileObject()?["country"].AsString()?.Trim() ?? "";
            if (profileCountry.Length > 0)
            {
                var wanted = Questions.UnambiguousControlValue(control, options, profileCountry) ?? profileCountry;
                return ProfileChoiceFits(answer, wanted, profileCountry, control, options) ? wanted : null;
            }
        }
        if (AsksForHomeState(question))
        {
            var profileState = Db.GetProfileObject()?["state"].AsString()?.Trim() ?? "";
            if (profileState.Length > 0)
            {
                var wanted = Questions.UnambiguousControlValue(control, options, profileState) ?? Questions.ExpandUsState(profileState) ?? profileState;
                return ProfileChoiceFits(answer, wanted, profileState, control, options) ? wanted : null;
            }
        }
        if (LooksLikeLocationValue(answer) && !AsksForLocation(question) && !AsksForHistoryField(query))
            return null;
        if (AsksForGeocodeCity(question) && IsOtherUsCity(answer) && HasProfileCity())
            return null;
        if (AsksForLocation(question) && (LooksLikeLocationValue(answer) || PlaceMatches(ProfilePlace() ?? "", answer)))
            return answer.Trim();
        if (question.Contains("unable to relocate", StringComparison.OrdinalIgnoreCase) && !IsYesNo(answer))
            return null;
        if (question.Contains("three factors", StringComparison.OrdinalIgnoreCase) && IsYesNo(answer))
            return null;
        var needed = RequiredSelections(question);
        if (needed > 1 && options.Length > 1)
        {
            var picked = MatchSelections(options, answer);
            if (picked.Count < needed) return null;
            return string.Join(" | ", picked.Take(needed));
        }
        if (question.Contains("non-compete", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(FindSavedAnswer(question))
            && string.IsNullOrWhiteSpace(FindFactOrSaved("employment.non_compete", Catalog.Find("non_compete")?.Prompt ?? "Are you subject to a non-compete or restrictive covenant?")))
            return null;
        if (answer.Equals("checked", StringComparison.OrdinalIgnoreCase) || answer.Equals("check", StringComparison.OrdinalIgnoreCase))
        {
            if (question.Contains("non-compete", StringComparison.OrdinalIgnoreCase))
            {
                var saved = FindSavedAnswer(question)
                    ?? FindFactOrSaved("employment.non_compete", Catalog.Find("non_compete")?.Prompt ?? "Are you subject to a non-compete or restrictive covenant?");
                if (!string.IsNullOrWhiteSpace(saved))
                    return Questions.UnambiguousControlValue(control, options, saved) ?? saved;
            }
            if (control is "checkbox" && options.Length <= 1) return "checked";
            var yes = Questions.UnambiguousControlValue(control, options, "Yes");
            if (!string.IsNullOrWhiteSpace(yes)) return yes;
            if (LooksYesNoQuestion(question)) return "Yes";
        }
        if ((LooksYesNoQuestion(question) || AsksForYears(question)) && !IsYesNo(answer) && !answer.Any(char.IsDigit) && options.All(o => !o.Equals(answer, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (LooksYesNoQuestion(question) && IsYesNo(answer))
        {
            if (answer.Equals("No", StringComparison.OrdinalIgnoreCase) && ResumeSupportsQuestion(question, query["context"]?["resume"] as JsonObject))
                return null;
            return Questions.UnambiguousControlValue(control, options, answer) ?? answer;
        }
        if (KeepsNestedHearAbout(question, options, answer))
            return answer.Trim();
        if ((control is "radio" or "select" or "combobox" or "checkbox") && options.Length > 0)
            return Questions.UnambiguousControlValue(control, options, answer);
        if (LooksYesNoQuestion(question) && !IsYesNo(answer) && !answer.StartsWith("Yes", StringComparison.OrdinalIgnoreCase) && !answer.StartsWith("No", StringComparison.OrdinalIgnoreCase))
            return null;
        return answer.Trim();
    }

    private string? FindResidenceAnswer(string question, string control, string[] options)
    {
        var profile = Db.GetProfileObject();
        var place = FirstNonEmpty(profile?["location"].AsString(), JoinLocation(profile ?? new JsonObject()), profile?["city"].AsString(), profile?["state"].AsString());
        if (string.IsNullOrWhiteSpace(place)) return null;
        var live = question.ToLowerInvariant();
        var here = place.ToLowerInvariant();
        var mentioned = new[] { "san francisco", "bay area", "chicago", "new york", "nyc", "seattle", "austin", "boston", "denver", "atlanta" }
            .Where(live.Contains)
            .ToList();
        if (mentioned.Count == 0) return null;
        var yes = mentioned.Any(here.Contains) || (here.Contains("st. petersburg") || here.Contains("saint petersburg") ? mentioned.Any(m => m.Contains("petersburg")) : false);
        var answer = yes ? "Yes" : "No";
        return Questions.UnambiguousControlValue(control, options, answer) ?? answer;
    }

    private static bool AsksForEmail(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "email" or "email address" or "e mail" or "e mail address";
    }

    private static bool AsksForPhone(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "phone" or "phone number" or "mobile" or "mobile phone" or "mobile number"
            or "cell" or "cell phone" or "cell number" or "telephone" or "telephone number" or "contact number";
    }

    private static bool AsksForCountryPhoneCode(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "country phone code" or "phone country code" or "country code" or "dial code" or "phone code";
    }

    private static string? CountryPhoneCode(JsonObject profile)
    {
        var country = profile["country"].AsString()?.Trim() ?? "";
        if (country.Length == 0) return null;
        if (Questions.IsUnitedStatesCountry(country))
            return "United States of America (+1)";
        return country;
    }

    private static bool AsksForFullName(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "name" or "full name" or "legal name" or "your name";
    }

    internal static bool IsProfileContactQuestion(string question)
    {
        if (AsksForEmail(question) || AsksForPhone(question) || AsksForFullName(question)) return true;
        var normalized = Questions.Canonicalize(question).Trim();
        if (normalized is "first name" or "last name" or "given name" or "family name" or "surname"
            or "linkedin" or "linkedin url" or "linkedin profile" or "linkedin profile url"
            or "github" or "github url" or "street" or "street address" or "address"
            or "city" or "state" or "postal code" or "zip" or "zip code" or "country"
            or "country phone code" or "phone country code" or "country code"
            or "location" or "current location" or "location city")
            return true;
        return question.Contains("linkedin", StringComparison.OrdinalIgnoreCase)
            || question.Contains("github", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ProfileChoiceFits(string answer, string wanted, string profile, string control, string[] options)
    {
        var current = answer.Trim();
        if (current.Equals(wanted, StringComparison.OrdinalIgnoreCase) || current.Equals(profile, StringComparison.OrdinalIgnoreCase))
            return true;
        var expandedCurrent = Questions.ExpandUsState(current);
        var expandedProfile = Questions.ExpandUsState(profile) ?? Questions.ExpandUsState(wanted);
        if (expandedCurrent is not null && expandedProfile is not null
            && expandedCurrent.Equals(expandedProfile, StringComparison.OrdinalIgnoreCase))
            return true;
        if (Questions.IsUnitedStatesCountry(current)
            && (Questions.IsUnitedStatesCountry(wanted) || Questions.IsUnitedStatesCountry(profile)))
            return true;
        var mapped = Questions.UnambiguousControlValue(control, options, current);
        return !string.IsNullOrWhiteSpace(mapped) && mapped.Equals(wanted, StringComparison.OrdinalIgnoreCase);
    }

    private static bool AsksForCountry(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "country" or "country region" or "country of residence";
    }

    private static bool AsksForHomeState(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "state" or "state province" or "state/province" or "province";
    }

    private const string MainlandUsStates = "Alabama, Arizona, Arkansas, California, Colorado, Connecticut, Delaware, Florida, Georgia, Idaho, Illinois, Indiana, Iowa, Kansas, Kentucky, Louisiana, Maine, Maryland, Massachusetts, Michigan, Minnesota, Mississippi, Missouri, Montana, Nebraska, Nevada, New Hampshire, New Jersey, New Mexico, New York, North Carolina, North Dakota, Ohio, Oklahoma, Oregon, Pennsylvania, Rhode Island, South Carolina, South Dakota, Tennessee, Texas, Utah, Vermont, Virginia, Washington, West Virginia, Wisconsin, Wyoming";

    private static bool AsksForLanguageLevel(JsonObject query)
    {
        var question = (query["question"].AsString() ?? "").Trim().TrimEnd('*', '✱', ' ');
        var normalized = Questions.Canonicalize(question).Trim();
        var context = query["fieldContext"].AsString() ?? "";
        var options = Strings(query["options"]);
        var levelLabel = normalized is "level" or "overall" or "proficiency" or "language proficiency"
            || question.Contains("language level", StringComparison.OrdinalIgnoreCase)
            || question.Contains("proficiency", StringComparison.OrdinalIgnoreCase);
        if (!levelLabel) return false;
        if (normalized is not "level") return true;
        return context.Contains("Language", StringComparison.OrdinalIgnoreCase)
            || options.Any(option => option.Contains("C2", StringComparison.OrdinalIgnoreCase) || option.Contains("A2", StringComparison.OrdinalIgnoreCase) || option.Contains("Elementary", StringComparison.OrdinalIgnoreCase) || option.Contains("Native", StringComparison.OrdinalIgnoreCase));
    }

    private static string? FindLanguageLevelAnswer(JsonObject query)
    {
        var options = Strings(query["options"]);
        return options.FirstOrDefault(option => option.Contains("C2", StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault(option => option.Contains("Native", StringComparison.OrdinalIgnoreCase) || option.Contains("Proficient", StringComparison.OrdinalIgnoreCase))
            ?? "C2 (Proficient/Native Speaker)";
    }

    private static bool IsBeginnerLanguageLevel(string? value)
    {
        var text = (value ?? "").Trim();
        return text.StartsWith("A1", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("A2", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Elementary", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Beginner", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AsksForRemoteWorkStates(string question)
    {
        var text = question.ToLowerInvariant();
        if (!text.Contains("state")) return false;
        if (text.Contains("current location") || text.Contains("city, state")) return false;
        return text.Contains("remote") || text.Contains("able to work");
    }

    private static bool MainlandStatesFit(string answer)
    {
        var text = answer ?? "";
        var hits = 0;
        foreach (var state in MainlandUsStates.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (text.Contains(state, StringComparison.OrdinalIgnoreCase)) hits++;
        }
        return hits >= 48;
    }

    private static bool AsksForHomeCity(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "city";
    }

    private static bool AsksForPostalCode(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "postal code" or "zip" or "zip code";
    }

    private static bool AsksForStreet(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "street" or "street address" or "address" or "address line 1";
    }

    private static bool AsksForLocation(string question)
    {
        if (AsksForSponsorship(question) || AsksForResidenceChoice(question) || AsksForWorkAuthStatus(question)) return false;
        if (Catalog.MatchLoose(question)?.Id == "remote_location") return true;
        var text = question.ToLowerInvariant();
        return text.Contains("current location") || text.Contains("location (city)") || text is "location" or "city"
            || text.Contains("city and state") || text.Contains("where are you located") || text.Contains("where do you live");
    }

    private static bool AsksForGeocodeCity(string question)
    {
        var text = question.ToLowerInvariant();
        return text.Contains("location (city)") || text is "location" or "city" || text.Contains("candidate location");
    }

    private static bool IsOtherUsCity(string answer)
    {
        var text = answer.ToLowerInvariant();
        return text.Contains("other") && (text.Contains("us city") || text.Contains("specify") || text.Contains("u.s. city"));
    }

    private string? ProfilePlace()
    {
        var profile = Db.GetProfileObject();
        return FirstNonEmpty(profile?["location"].AsString(), JoinLocation(profile ?? new JsonObject()), profile?["city"].AsString());
    }

    private bool HasProfileCity() => !string.IsNullOrWhiteSpace(ProfilePlace());

    private static bool AsksForSponsorship(string question)
    {
        var text = question.ToLowerInvariant();
        return text.Contains("visa") || text.Contains("sponsorship") || text.Contains("work permit");
    }

    private static bool AsksForResidenceChoice(string question)
    {
        var text = question.ToLowerInvariant();
        return (text.Contains("live in") || text.Contains("located in") || text.Contains("reside")) && (text.Contains(" or ") || text.Contains("bay area") || text.Contains("metro"));
    }

    private static bool AsksForSanctionsChoice(string question)
    {
        var text = question.ToLowerInvariant();
        return text.Contains("sanctions") || text.Contains("export control")
            || text.Contains("prior question other than")
            || (text.Contains("none of the above") && (text.Contains("cuba") || text.Contains("iran") || text.Contains("north korea")));
    }

    private string? FindSanctionsAnswer(string question, string control, string[] options)
    {
        if (!ConfirmedOutsideSanctionedCountries()) return null;
        var text = question.ToLowerInvariant();
        if (text.Contains("prior question other than"))
        {
            var notApplicable = options.FirstOrDefault(o =>
                o.Contains("Not applicable", StringComparison.OrdinalIgnoreCase)
                && o.Contains("none of the above", StringComparison.OrdinalIgnoreCase));
            return notApplicable is null ? null : Questions.UnambiguousControlValue(control, options, notApplicable) ?? notApplicable;
        }

        var none = options.FirstOrDefault(o => o.Equals("None of the above", StringComparison.OrdinalIgnoreCase));
        if (none is null) return null;
        if (options.Any(o => o.Contains("Russia or Belarus", StringComparison.OrdinalIgnoreCase)) && !ConfirmedWillingToRelocate())
        {
            var place = (ProfilePlace() ?? "").ToLowerInvariant();
            if (place.Contains("russia") || place.Contains("belarus")) return null;
        }
        return Questions.UnambiguousControlValue(control, options, none) ?? none;
    }

    private bool ConfirmedOutsideSanctionedCountries()
    {
        var located = FindSavedAnswer("Are you located in the following countries: Cuba, Iran, North Korea, Syria, Russia and the Crimea, Donetsk, and Luhansk regions of Ukraine");
        var citizen = FindSavedAnswer("Please indicate whether you are either a citizen or resident of any of the following countries: Cuba, Iran, North Korea, Syria or Crimea Region of Ukraine.");
        if (!string.Equals(located, "No", StringComparison.OrdinalIgnoreCase) || !string.Equals(citizen, "No", StringComparison.OrdinalIgnoreCase))
            return false;
        var place = string.Join(" ", new[]
        {
            ProfilePlace() ?? "",
            Db.GetProfileObject()?["country"].AsString() ?? "",
            Db.GetProfileObject()?["state"].AsString() ?? "",
        }).ToLowerInvariant();
        if (place.Trim().Length == 0) return false;
        return !new[] { "cuba", "iran", "north korea", "syria", "russia", "belarus", "crimea", "donetsk", "luhansk", "zaporizhzhia", "kherson" }.Any(place.Contains);
    }

    private bool ConfirmedWillingToRelocate()
    {
        var saved = FindSavedAnswer("Are you willing to relocate for this role?")
            ?? FindSavedAnswer("Are you open to relocate/work in other cities?");
        return string.Equals(saved, "Yes", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AsksForPublications(string question)
    {
        var text = question.ToLowerInvariant();
        return text.Contains("publication") || text.Contains("scholarly") || text.Contains("academic literature");
    }

    private static bool ResumeMentionsPublications(JsonObject? resume)
    {
        var blob = resume?.ToJsonString() ?? "";
        return blob.Contains("publication", StringComparison.OrdinalIgnoreCase)
            || blob.Contains("published", StringComparison.OrdinalIgnoreCase)
            || blob.Contains("arxiv", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksYesNoQuestion(string question) =>
        Regex.IsMatch(question, @"^\s*(are|do|does|did|will|have|has|can|is)\b", RegexOptions.IgnoreCase);

    private static bool AsksForWorkAuthYesNo(string question)
    {
        if (AsksForWorkAuthStatus(question) || AsksForSponsorship(question)) return false;
        var text = question.ToLowerInvariant();
        return text.Contains("authorized to work") || text.Contains("legally authorized") || text.Contains("eligible to work") || text.Contains("right to work");
    }

    private static bool AsksForYears(string question) =>
        Regex.IsMatch(question, @"\byears?\b.+\b(experience|expereince)\b|\b(experience|expereince)\b.+\byears?\b", RegexOptions.IgnoreCase);

    private static bool ResumeSupportsQuestion(string question, JsonObject? resume)
    {
        var skills = ResumeSkills(resume);
        return skills.Any(skill => skill.Length > 1 && ContainsSkill(question, skill));
    }

    private static bool ContainsSkill(string question, string skill)
    {
        if (skill.Length <= 2)
            return Regex.IsMatch(question, @"\b" + Regex.Escape(skill) + @"\b", RegexOptions.IgnoreCase);
        return question.Contains(skill, StringComparison.OrdinalIgnoreCase);
    }

    private bool LooksLikeLocationValue(string answer)
    {
        var profile = Db.GetProfileObject();
        var place = FirstNonEmpty(profile?["location"].AsString(), JoinLocation(profile ?? new JsonObject()), profile?["city"].AsString());
        if (string.IsNullOrWhiteSpace(place) || string.IsNullOrWhiteSpace(answer)) return false;
        if (answer.Contains(place, StringComparison.OrdinalIgnoreCase)) return true;
        var city = profile?["city"].AsString()?.Replace("City of ", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (!string.IsNullOrWhiteSpace(city) && answer.Contains(city, StringComparison.OrdinalIgnoreCase)) return true;
        return answer.Contains("petersburg", StringComparison.OrdinalIgnoreCase) && (place.Contains("petersburg", StringComparison.OrdinalIgnoreCase) || (city?.Contains("petersburg", StringComparison.OrdinalIgnoreCase) ?? false));
    }

    private static bool LooksLikePlace(string text)
    {
        var value = text.ToLowerInvariant();
        return value.Contains("metro") || value.Contains("bay area") || value.Contains("united states") || value.Contains("outside of the us")
            || Regex.IsMatch(value, @"\b(al|ak|az|ar|ca|co|ct|de|fl|ga|hi|id|il|in|ia|ks|ky|la|me|md|ma|mi|mn|ms|mo|mt|ne|nv|nh|nj|nm|ny|nc|nd|oh|ok|or|pa|ri|sc|sd|tn|tx|ut|vt|va|wa|wv|wi|wy)\b");
    }

    private string? FindHistoryAnswer(JsonObject query)
    {
        if (!AsksForHistoryField(query)) return null;
        var role = MatchHistoryRole(query);
        if (role is null) return null;
        var question = Questions.Canonicalize(query["question"].AsString() ?? "").Trim();
        if (question is "job title" or "title")
            return FirstNonEmpty(role["role_title"].AsString(), role["title"].AsString());
        if (question is "company" or "company name" or "employer")
            return FirstNonEmpty(role["company_name"].AsString(), role["company"].AsString());
        if (question is "location" or "job location" or "work location")
            return role["location"].AsString()?.Trim();
        if (question is "role description" or "description" or "responsibilities")
            return RoleDescription(role);
        if (question is "from" or "start date" or "from date")
            return HistoryDate(role, start: true);
        if (question is "to" or "end date" or "to date")
            return HistoryDate(role, start: false);
        if (question is "month" or "year")
            return HistoryDatePart(role, query, question);
        if (question.Contains("currently work here"))
            return HistoryCurrent(role) ? "Yes" : "No";
        return null;
    }

    private static bool AsksForHistoryField(JsonObject query)
    {
        var question = query["question"].AsString() ?? "";
        var context = query["fieldContext"].AsString() ?? "";
        if (!context.Contains("Work Experience", StringComparison.OrdinalIgnoreCase)) return false;
        var normalized = Questions.Canonicalize(question).Trim();
        if (normalized is "month" or "year")
            return HistoryDateSide(context).Length > 0;
        return AsksForHistoryLabel(question) || normalized is "from" or "to" or "start date" or "end date" or "from date" or "to date"
            || question.Contains("currently work here", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AsksForHistoryLabel(string question)
    {
        var normalized = Questions.Canonicalize(question).Trim();
        return normalized is "role description" or "job title" or "company" or "company name" or "employer"
            or "location" or "job location" or "work location" or "description" or "responsibilities";
    }

    private JsonObject? MatchHistoryRole(JsonObject query)
    {
        var resume = query["context"]?["resume"] as JsonObject ?? ContextFromQuery(query)["resume"] as JsonObject;
        if (resume?["experience"] is not JsonArray experience || experience.Count == 0) return null;
        var roles = experience.OfType<JsonObject>().ToList();
        var context = query["fieldContext"].AsString() ?? "";
        var index = HistoryIndex(context);
        if (index >= 1 && index <= roles.Count) return roles[index - 1];
        var byCompany = roles.Where(role =>
        {
            var company = FirstNonEmpty(role["company_name"].AsString(), role["company"].AsString());
            if (string.IsNullOrWhiteSpace(company)) return false;
            var compactContext = Regex.Replace(context, @"[^a-z0-9]+", "", RegexOptions.IgnoreCase);
            var compactCompany = Regex.Replace(company, @"[^a-z0-9]+", "", RegexOptions.IgnoreCase);
            return compactCompany.Length > 2 && compactContext.Contains(compactCompany, StringComparison.OrdinalIgnoreCase);
        }).ToList();
        if (byCompany.Count == 1) return byCompany[0];
        var byDates = roles.Where(role =>
        {
            var start = HistoryDate(role, start: true);
            var end = HistoryDate(role, start: false);
            return start.Length > 0 && context.Contains(start, StringComparison.OrdinalIgnoreCase)
                && (end.Length == 0 || context.Contains(end, StringComparison.OrdinalIgnoreCase) || HistoryCurrent(role));
        }).ToList();
        if (byDates.Count == 1) return byDates[0];
        return null;
    }

    private static int HistoryIndex(string context)
    {
        var match = Regex.Match(context, @"Work Experience\s+(\d+)", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var index) ? index : 0;
    }

    private static string RoleDescription(JsonObject role)
    {
        var text = role["role_description"].AsString()?.Trim() ?? role["description"].AsString()?.Trim() ?? "";
        if (text.Length > 0) return text;
        if (role["bullets"] is not JsonArray bullets) return "";
        var lines = new List<string>();
        foreach (var bullet in bullets)
        {
            var line = bullet.AsString()?.Trim() ?? "";
            if (line.Length == 0) continue;
            lines.Add(line.StartsWith("•", StringComparison.Ordinal) ? line : "• " + line);
        }
        return string.Join("\n", lines);
    }

    private static string HistoryDateSide(string context)
    {
        var local = (context ?? "").Split('|')[0];
        if (Regex.IsMatch(local, @"\bto\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(local, @"\bfrom\b", RegexOptions.IgnoreCase))
            return "to";
        if (Regex.IsMatch(local, @"\bfrom\b", RegexOptions.IgnoreCase))
            return "from";
        return "";
    }

    private static string HistoryDatePart(JsonObject role, JsonObject query, string question)
    {
        var side = HistoryDateSide(query["fieldContext"].AsString() ?? "");
        if (side.Length == 0) return "";
        var date = HistoryDate(role, start: side == "from");
        var parts = date.Split('/');
        if (parts.Length < 2) return "";
        if (question == "year") return parts[1];
        var month = parts[0].TrimStart('0');
        return month.Length == 0 ? "0" : month;
    }

    private static string HistoryDate(JsonObject role, bool start)
    {
        var raw = start
            ? FirstNonEmpty(role["start"].AsString(), role["startDate"].AsString(), role["dates"].AsString())
            : FirstNonEmpty(role["end"].AsString(), role["endDate"].AsString());
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var match = Regex.Match(raw, @"(\d{1,2})/(\d{4})");
        if (match.Success) return match.Groups[1].Value.PadLeft(2, '0') + "/" + match.Groups[2].Value;
        match = Regex.Match(raw, @"(\d{4})");
        return match.Success ? match.Groups[1].Value : raw.Trim();
    }

    private static bool HistoryCurrent(JsonObject role)
    {
        var end = FirstNonEmpty(role["end"].AsString(), role["endDate"].AsString()) ?? "";
        return end.Length == 0 || Regex.IsMatch(end, @"present|current|now", RegexOptions.IgnoreCase);
    }

    private static bool HistoryValueFits(string question, string answer, string wanted)
    {
        var current = Regex.Replace(answer.Trim(), @"\s+", " ");
        var expect = Regex.Replace(wanted.Trim(), @"\s+", " ");
        if (current.Equals(expect, StringComparison.OrdinalIgnoreCase)) return true;
        var normalized = Questions.Canonicalize(question).Trim();
        if (normalized is "role description" or "description" or "responsibilities")
        {
            var first = expect.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? expect;
            first = first.TrimStart('•', ' ');
            var probe = first.Length > 72 ? first[..72] : first;
            return probe.Length >= 24 && current.Contains(probe, StringComparison.OrdinalIgnoreCase);
        }
        if (normalized is "location" or "job location" or "work location")
        {
            var left = Regex.Replace(current, @"[^a-z0-9]+", "", RegexOptions.IgnoreCase);
            var right = Regex.Replace(expect, @"[^a-z0-9]+", "", RegexOptions.IgnoreCase);
            return left.Length > 2 && right.Length > 2 && (left.Contains(right, StringComparison.OrdinalIgnoreCase) || right.Contains(left, StringComparison.OrdinalIgnoreCase));
        }
        if (normalized is "from" or "to" or "start date" or "end date" or "from date" or "to date")
        {
            var left = Regex.Replace(current, @"\D", "");
            var right = Regex.Replace(expect, @"\D", "");
            return left.Length > 0 && left == right;
        }
        if (normalized is "month" or "year")
        {
            var left = Regex.Replace(current, @"\D", "").TrimStart('0');
            var right = Regex.Replace(expect, @"\D", "").TrimStart('0');
            return left.Length > 0 && left == right;
        }
        if (question.Contains("currently work here", StringComparison.OrdinalIgnoreCase))
        {
            var wantOn = expect.StartsWith("yes", StringComparison.OrdinalIgnoreCase) || expect is "checked" or "true";
            var isOn = current.StartsWith("yes", StringComparison.OrdinalIgnoreCase) || current is "checked" or "true";
            var wantOff = expect.StartsWith("no", StringComparison.OrdinalIgnoreCase) || expect is "unchecked" or "false";
            if (wantOn) return isOn;
            if (wantOff) return !isOn;
            return current.StartsWith(expect, StringComparison.OrdinalIgnoreCase);
        }
        return current.Equals(expect, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PlaceMatches(string place, string option)
    {
        var here = place.ToLowerInvariant();
        var there = option.ToLowerInvariant();
        if (here.Length == 0 || there.Length == 0) return false;
        if (there.Contains(here) || here.Contains(there)) return true;
        var city = here.Split(',')[0].Trim();
        if (city.Length > 2 && there.Contains(city)) return true;
        if ((here.Contains("saint petersburg") || here.Contains("st. petersburg") || here.Contains("st petersburg"))
            && (there.Contains("tampa") || there.Contains("sarasota") || there.Contains("petersburg")))
            return true;
        return false;
    }
}
