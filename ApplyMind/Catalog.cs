namespace ApplyFlow.Desktop.ApplyMind;

internal sealed record CatalogQuestion(string Id, string Prompt, string[] Aliases, string[] Options);

internal static class Catalog
{
    public static readonly CatalogQuestion[] Questions =
    [
        new("work_auth_us", "Are you legally authorized to work in the United States?",
            [
                "Are you authorized to work in the US?",
                "Are you legally eligible to work in the United States?",
                "Do you have the legal right to work in the United States?",
                "Do you have the unrestricted right to work in the United States?",
                "Are you authorized to work lawfully in the United States?",
                "Work authorization status",
                "Are you eligible to work in this country?",
                "Are you legally authorized to work in the country you are based in?",
                "Are you legally authorized to work in the country where this role is located?",
                "Are you authorized to work in the country where the job is located?",
                "Are you authorized to work lawfully in the United States for this employer?",
                "Work authorization status",
                "Current work authorization status",
                "If hired, can you produce acceptable evidence of your identity and authorization to work in the country where this position is located?",
            ],
            ["Yes", "No"]),
        new("sponsorship", "Will you now or in the future require visa sponsorship for employment?",
            [
                "Do you require visa sponsorship?",
                "Will you require sponsorship for employment visa status?",
                "Do you now or in the future need H-1B sponsorship?",
                "Will you require immigration sponsorship to work?",
                "Will you now or in the future require sponsorship?",
                "Sponsorship required",
                "Do you require sponsorship to work in the United States?",
                "Do you require a visa sponsorship to work in the United States?",
                "Will you now or in the future require employer sponsorship to work in the United States?",
                "Wil you now or in the future require employer sponsorship to work in the United States?",
                "Will you now or in the future require employer sponsorship for employment visa status (e.g., H-1B)?",
                "Will you now or in the future need an employer to sponsor you for a work visa (e.g., H-1B, etc) in the country where you will be working?",
                "Will you now or in the future require visa sponsorship to work in the country where this role is located?",
                "Will you now or in the future require sponsorship for employment visa status in this country?",
                "Do you currently or will you in the future require employer sponsored work authorization in that location?",
                "If hired, will you require immigration assistance or employer sponsorship to begin employment or at any time in the future to continue working lawfully in the country where this position is located?",
                "Will you now or in the future require sponsorship to work in the U.S.?",
                "Will you now or in the future require sponsorship for employment visa status (e.g., H-1B visa status)?",
            ],
            ["Yes", "No"]),
        new("age_18", "Are you at least 18 years of age?",
            [
                "Are you over 18?",
                "Are you 18 years of age or older?",
                "Can you provide proof that you are at least 18?",
            ],
            ["Yes", "No"]),
        new("export_control", "Are you a U.S. person as defined for export-control purposes?",
            [
                "Are you a U.S. person under ITAR/EAR?",
                "Export control — U.S. person status",
                "ITAR / EAR eligibility",
            ],
            ["Yes", "No", "Prefer not to say"]),
        new("relocate", "Are you willing to relocate for this role?",
            [
                "Would you be willing to relocate?",
                "Are you open to relocation?",
                "Willingness to relocate",
            ],
            ["Yes", "No", "Already in the area"]),
        new("onsite_hybrid", "Are you able to work on-site / hybrid as required?",
            [
                "Can you work onsite?",
                "Are you able to commute to the office?",
                "Willingness to work in office",
                "Can you work hybrid (e.g. 3 days on-site)?",
                "Are you able to work from our US office three days per week?",
            ],
            ["Yes", "No"]),
        new("travel", "Are you willing to travel for this position?",
            [
                "Willingness to travel",
                "Can you travel as needed?",
                "Travel percentage acceptance",
                "Are you willing to travel",
                "Are you able to travel",
                "This role requires travel",
            ],
            ["Yes", "No", "Limited travel only"]),
        new("remote_location", "Where are you currently located? (city, state / country)",
            [
                "Current location",
                "Where are you based?",
                "City and state",
                "What is your current city of residence?",
                "Where are you located? (State/Province & Country)",
                "Place of Residence - Region",
                "Place of Residence - City",
                "Place of Residence City",
                "Location",
                "Location (City)",
                "Candidate Location",
                "What City and State do you live in?",
                "If \"other\" above, please specify city and state.",
                "Please specify city and state",
                "Where are you currently located?",
                "City",
            ],
            []),
        new("salary_expectation", "What are your salary expectations?",
            [
                "Expected salary",
                "Desired compensation",
                "Compensation expectations",
                "What is your desired pay?",
                "Expected annual salary",
                "Desired hourly rate",
                "Desired salary",
                "What are your hourly/salary expectations?",
                "Please indicate your desired salary range for this position",
                "What is your desired salary range for this role, including base and any variable or on-target earnings?",
                "What is your base salary expectation?",
                "Base salary expectation",
                "What are your salary requirements?",
                "Salary requirement",
                "What is your expected compensation?",
                "What is your minimum salary requirement?",
                "Desired Compensation Range",
                "Desired Compensation Range:",
                "What is your desired salary range for the position you are applying to?",
            ],
            []),
        new("current_salary", "What is your current or most recent compensation?",
            [
                "Current salary",
                "Current annual salary",
                "Most recent base salary",
            ],
            []),
        new("start_date", "When can you start?",
            [
                "Available start date",
                "Earliest start date",
                "When are you available to start?",
                "When can you start a new role?",
                "What is your notice period?",
                "Notice period",
            ],
            []),
        new("criminal", "Have you ever been convicted of a felony?",
            [
                "Have you been convicted of a crime?",
                "Criminal background",
                "Conviction history",
                "Do you have a criminal record?",
            ],
            ["Yes", "No"]),
        new("background_check", "Do you consent to a background check?",
            [
                "Background check consent",
                "Are you willing to undergo a background check?",
            ],
            ["Yes", "No"]),
        new("clearance", "Do you hold an active security clearance?",
            [
                "Security clearance",
                "Clearance level",
                "Do you have a security clearance?",
                "TS/SCI clearance",
            ],
            ["None", "Confidential", "Secret", "Top Secret", "TS/SCI", "Public Trust", "Prefer not to say"]),
        new("previous_employee", "Have you previously worked for this company?",
            [
                "Have you ever been employed by this company?",
                "Former employee?",
                "Previously employed here?",
                "Are you a current or former employee?",
            ],
            ["Yes", "No"]),
        new("relative", "Do you have relatives who work for this company?",
            [
                "Do any of your relatives work here?",
                "Family members employed by the company?",
                "Related to a current employee?",
                "Do you have any relatives currently employed",
                "Are you related to anyone who works here?",
            ],
            ["Yes", "No"]),
        new("years_total", "How many years of professional experience do you have?",
            [
                "Years of experience",
                "Total years of work experience",
                "How many years have you worked in this field?",
                "Years of Experience:",
                "How many years of experience do you have as a software engineer?",
            ],
            []),
        new("years_relevant", "How many years of relevant experience do you have for this role?",
            [
                "Years of relevant experience",
                "Relevant years of experience",
                "Experience related to this position",
            ],
            []),
        new("degree", "What is your highest level of education?",
            [
                "Highest degree",
                "Education level",
                "Highest educational qualification",
                "Do you have a bachelor's degree?",
                "Do you have a bachelor's degree (4-year degree)?",
                "Do you have a bachelor's degree (4-year degree) in Computer Science, Computer Engineering, or closely related STEM field?",
                "Degree",
            ],
            ["High school", "Associate", "Bachelor's", "Master's", "Doctorate / PhD", "Other", "Prefer not to say"]),
        new("linkedin", "LinkedIn profile URL",
            [
                "LinkedIn",
                "LinkedIn URL",
                "Link to your LinkedIn profile",
                "Linkedin",
                "LinkedIn Profile",
                "LinkedIn Profile * (required)",
                "LinkedIn or Professional Website:",
            ],
            []),
        new("portfolio", "Portfolio, GitHub, or personal website",
            [
                "Portfolio URL",
                "GitHub URL",
                "Personal website",
                "Website / portfolio",
                "Website",
                "Portfolio/Other URL",
            ],
            []),
        new("why_us", "Why are you interested in this role / company?",
            [
                "Why do you want to work here?",
                "What interests you about this position?",
                "Why this company?",
                "Tell us why you are a good fit",
                "Why did you decide to apply to this role?",
                "Why do you want to join this company?",
                "Why are you interested in this position?",
            ],
            []),
        new("hear_about", "How did you hear about this job?",
            [
                "How did you hear about us?",
                "How did you find this position?",
                "Where did you hear about this opportunity?",
                "How did you learn about this role?",
                "Source of application",
                "How did you first hear about this job?",
                "How did you hear about the position?",
                "How did you hear about Twilio?",
                "Source Details",
                "Source Detail",
            ],
            ["LinkedIn", "Indeed", "Indeed.com", "Dice", "Company website", "Referral", "Recruiter", "Job board", "Other"]),
        new("referral_name", "If referred, who referred you?",
            [
                "Referral name",
                "Referred by",
                "Employee referral name",
                "Who referred you?",
            ],
            []),
        new("gender", "Gender (voluntary)",
            [
                "Gender identity",
                "What is your gender?",
                "Sex",
                "Gender",
                "How would you describe your gender identity?",
                "How would you describe your gender identity? (mark all that apply)",
                "Input gender",
                "Voluntary Self-Identification of Gender",
            ],
            ["Male", "Female", "Non-binary", "Prefer to self-describe", "Prefer not to say"]),
        new("race", "Race / ethnicity (voluntary)",
            [
                "Ethnicity",
                "Racial / ethnic background",
                "How would you describe your racial/ethnic background?",
                "How would you describe your racial/ethnic background? (mark all that apply)",
                "Please identify your race",
                "Race / Ethnicity",
                "Race",
                "Voluntary Self-Identification of Race/Ethnicity",
                "What is your ethnicity?",
                "What is your race?",
            ],
            ["American Indian or Alaska Native", "Asian", "Black or African American", "Hispanic or Latino", "Native Hawaiian or Other Pacific Islander", "White", "Two or more races", "Prefer not to say"]),
        new("veteran", "Veteran status (voluntary)",
            [
                "Protected veteran status",
                "Are you a veteran?",
                "Military service status",
                "Are you a veteran or active member of the United States Armed Forces?",
                "Veteran Status",
                "VeteranStatus",
                "Protected Veteran Status",
                "Veteran",
                "Do you identify as one of the following protected veterans",
            ],
            ["I am not a protected veteran", "I identify as a protected veteran", "I am a veteran but not a protected veteran", "Prefer not to say"]),
        new("disability", "Disability status (voluntary)",
            [
                "Do you have a disability?",
                "Disability / accommodation",
                "Voluntary self-identification of disability",
                "Do you have a disability or chronic condition (physical, visual, auditory, cognitive, mental, emotional, or other) that substantially limits one or more of your major life activities, including mobility, communication (seeing, hearing, speaking), and learning?",
            ],
            ["Yes, I have a disability", "No, I do not have a disability", "Prefer not to say"]),
        new("pronouns", "Pronouns (optional)",
            [
                "Preferred pronouns",
                "What are your pronouns?",
            ],
            ["he/him", "she/her", "they/them", "Prefer not to say"]),
        new("sexual_orientation", "Sexual orientation (voluntary)",
            [
                "How would you describe your sexual orientation?",
                "How would you describe your sexual orientation? (mark all that apply)",
                "Voluntary Self-Identification of Sexual Orientation",
                "Sexual orientation",
            ],
            ["I don't wish to answer", "Prefer not to say"]),
        new("privacy_consent", "I agree to the privacy policy / data processing terms",
            [
                "Privacy consent",
                "I consent to processing of my personal data",
                "GDPR consent",
                "I agree that the company may store my data and contact me",
                "By submitting my personal data and CV, I agree that the company may store my data and contact me",
                "By submitting my personal data and CV, I agree that Infobip may store my data and contact me",
                "I agree that Infobip may store my data and contact me",
                "I agree to the privacy notice",
                "I agree to the privacy policy",
                "I have read and accept the Privacy and Cookie Notice",
                "I have read and accept the terms of the Privacy and Cookie Notice",
            ],
            ["checked"]),
        new("sms_consent", "I consent to receiving SMS / text messages about my application",
            [
                "SMS consent",
                "Text message consent",
                "May we text you?",
            ],
            ["checked"]),
        new("truthful", "I certify that the information provided is true and complete",
            [
                "I attest the information is accurate",
                "Certification of accuracy",
                "I agree the application is truthful",
            ],
            ["checked"]),
        new("contact_employer", "May we contact your current employer?",
            [
                "Can we contact your current employer?",
                "Permission to contact current employer",
            ],
            ["Yes", "No"]),
        new("non_compete", "Are you subject to a non-compete or restrictive covenant?",
            [
                "Non-compete agreement",
                "Restrictive covenant",
                "Do you have a non-compete?",
                "Do you currently have, or are you subject to, any non-compete, non-solicitation, confidentiality, or other restrictive agreements with a current or former employer that may limit or affect your ability to perform in a role at Impiricus?",
            ],
            ["Yes", "No"]),
        new("preferred_name", "Preferred first name / name you go by",
            [
                "Preferred name",
                "Name you prefer to go by",
                "Chosen name",
            ],
            []),
    ];

    private static readonly Dictionary<string, CatalogQuestion> ById = Questions.ToDictionary(q => q.Id);

    public static CatalogQuestion? Find(string id) => ById.GetValueOrDefault(id);

    public static CatalogQuestion? Match(string question)
    {
        var hit = MatchExact(question);
        if (hit != null) return hit;
        var stripped = StripHelp(question);
        return stripped.Length > 0 && stripped != question.Trim() ? MatchExact(stripped) : null;
    }

    private static CatalogQuestion? MatchExact(string question)
    {
        var live = ApplyFlow.Desktop.ApplyMind.Questions.Canonicalize(question).Trim();
        if (live.Length == 0) return null;
        var compact = live.Replace(" ", "", StringComparison.Ordinal);
        foreach (var item in Questions)
        {
            foreach (var text in item.Aliases.Prepend(item.Prompt))
            {
                var alias = ApplyFlow.Desktop.ApplyMind.Questions.Canonicalize(text).Trim();
                if (alias == live || alias.Replace(" ", "", StringComparison.Ordinal) == compact) return item;
            }
        }
        return null;
    }

    private static string StripHelp(string question)
    {
        var text = question ?? "";
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*\*?\s*Disclosure will not affect[\s\S]*$", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*\*+\s*$", " ");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim().TrimEnd('*', ' ');
    }

    public static CatalogQuestion? MatchPattern(string question)
    {
        var bare = Bare(question);
        return Match(question) ?? Match(bare) ?? MatchLoose(question) ?? MatchLoose(bare) ?? Closest(bare.Length > 0 ? bare : question, 0.7);
    }

    public static CatalogQuestion? MatchLoose(string question)
    {
        var exact = Match(question);
        if (exact != null) return exact;
        var hit = Closest(question, 0.78);
        if (hit != null) return hit;
        var stripped = StripHelp(question);
        return stripped.Length > 0 && stripped != question.Trim() ? Closest(stripped, 0.78) : null;
    }

    private static CatalogQuestion? Closest(string question, double minimum)
    {
        CatalogQuestion? best = null;
        var bestScore = 0d;
        foreach (var item in Questions)
        {
            foreach (var text in item.Aliases.Prepend(item.Prompt))
            {
                var words = ApplyFlow.Desktop.ApplyMind.Questions.QuestionWords(text);
                if (words.Count == 0) continue;
                if (words.Count < 2 && ApplyFlow.Desktop.ApplyMind.Questions.QuestionWords(question).Count > 3) continue;
                var score = ApplyFlow.Desktop.ApplyMind.Questions.QuestionSimilarity(question, text);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = item;
                }
            }
        }
        return bestScore >= minimum ? best : null;
    }

    private static string Bare(string question)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(question ?? "", @"\([^)]*\)", " ");
        var half = text.Length / 2;
        if (text.Length >= 24 && text[..half].Trim() == text[half..].Trim().TrimStart('*', ' ')) text = text[..half];
        text = System.Text.RegularExpressions.Regex.Replace(text, @"this job has application limits.*$", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\*|required|if applicable", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim().TrimEnd(':', '.', '?', '*');
    }
}
