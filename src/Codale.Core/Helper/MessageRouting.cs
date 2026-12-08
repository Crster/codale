using System.Text.RegularExpressions;

using Codale.Core.Agents;

namespace Codale.Core.Helper;

/// <summary>The mode for a chat turn.</summary>
public enum RouteIntent
{
    Ask,
    Plan,
    Act,
}

/// <summary>The local mode for the original message. Confidence is used to skip optional session classification.</summary>
public sealed record RouteDecision(string Text, RouteIntent Intent, bool NewTopic, bool Confident = false);

/// <summary>Conservative, local mode selection. Ambiguous messages stay in the main chat.</summary>
public static partial class MessageRouting
{
    public static RouteDecision RouteWithoutModel(string message)
    {
        var text = Normalize(message);
        var sentences = SentenceBreak().Split(text);
        var readOnly = NoEdits().IsMatch(text);
        if (sentences.Any(part => PlanRequest().IsMatch(RequestText(part))) ||
            PlanFirst().IsMatch(text) || readOnly && DesignRequest().IsMatch(text))
            return new(message, RouteIntent.Plan, NewTopic: false, Confident: true);

        if (readOnly || text.Length > 0 && sentences.All(part => string.IsNullOrWhiteSpace(part) || IsQuestion(part)) &&
            !IsChangeRequest(sentences))
            return new(message, RouteIntent.Ask, NewTopic: false, Confident: true);

        if (sentences.Any(part => ProjectWideChange().IsMatch(RequestText(part))))
            return new(message, RouteIntent.Plan, NewTopic: false, Confident: true);

        var bounded = IsGoAhead(text) || text.Length <= 200 && CountWords(text) <= 24 &&
            sentences.Count(part => !string.IsNullOrWhiteSpace(part)) == 1 &&
            ChangeVerbPattern().IsMatch(RequestText(text));
        return new(message, RouteIntent.Act, NewTopic: false, Confident: bounded);
    }

    private static string RequestText(string text) =>
        SessionTitles.StripFillers(LeadIn().Replace(StripListMarker().Replace(text.Trim(), ""), ""));

    /// <summary>
    /// True when the message leans on what came before: a go-ahead, a reply opening
    /// with "also", "it", "that" or "try again", a word like "still" or "again", or
    /// too few words to be a subject of its own.
    /// </summary>
    public static bool IsFollowUp(string message)
    {
        var text = PolitenessPattern().Replace(message.Trim(), "");
        return CountWords(text) < 2 ||
            IsGoAhead(text) ||
            FollowUpOpener().IsMatch(text) ||
            BackReference().IsMatch(text) ||
            ContinuationPhrase().IsMatch(text) ||
            (CountWords(text) <= 6 && PronounObject().IsMatch(text)) ||
            ReactionOpener().IsMatch(text) ||
            AnswerToAgent().IsMatch(text) ||
            ReferencesPriorWork().IsMatch(text) ||
            (CountWords(text) <= 8 && ShortFeedback().IsMatch(text));
    }

    /// <summary>Opens as a reaction or approval of what the agent just said: "looks good, commit it", "great, now ...", "go for it".</summary>
    [GeneratedRegex(
        @"^(?:(?:great|good|nice|perfect|awesome|excellent|cool|exactly|agreed|thanks?|thank\s+you|thx|go\s+for\s+it|i\s+approve|i\s+agree|that\s+works|works\s+for\s+me|do\s+that|ship\s+it|lgtm|yes|yep|yeah|yup|ok|okay|sure|alright|approved?|proceed|go\s+ahead|continue|carry\s+on|keep\s+going)\b)",
        RegexOptions.IgnoreCase)]
    private static partial Regex ReactionOpener();

    /// <summary>Picks an option or answers a question the agent asked: "option 2", "the first one", "use the second approach", "what about X", "how about Y".</summary>
    [GeneratedRegex(
        @"^(?:(?:go\s+with|use|pick|choose|take|do|try|take)\s+)?(?:option|choice|approach|plan|variant|#)\s*[a-z0-9]\b|" +
        @"^(?:(?:go\s+with|use|pick|choose|take|do|try)\s+)?(?:the\s+)?(?:first|second|third|fourth|last|former|latter|other|1st|2nd|3rd)\s+(?:one|option|approach|choice|plan)\b|" +
        @"^(?:what|how)\s+about\b|^(?:and\s+)?(?:why|how)\s+(?:did|does|is|was|come)\s+(?:it|that|this|you)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex AnswerToAgent();

    /// <summary>Names the earlier work instead of a subject: "the above", "as discussed", "like you said", "per the plan", "the previous error", "your suggestion".</summary>
    [GeneratedRegex(
        @"\b(?:the\s+above|as\s+(?:discussed|planned|suggested|agreed|mentioned|said|before)|like\s+(?:you|we)\s+(?:said|discussed|suggested|planned)|per\s+the\s+plan|" +
        @"the\s+plan\s+(?:above|you|we)|your\s+(?:plan|suggestion|proposal|recommendation|answer|reply|response|fix|change|changes|code|implementation)|" +
        @"(?:that|the)\s+(?:error|bug|issue|problem|crash|fix|change|changes|plan|approach|result|output|log|logs)\s+(?:above|you|we|from\s+before|earlier)|" +
        @"you\s+(?:said|suggested|proposed|mentioned|recommended|wrote|ran|found)|we\s+(?:discussed|talked|planned|just)|just\s+now|a\s+moment\s+ago|so\s+far|" +
        @"what\s+you\s+(?:did|made|changed|wrote)|(?:last|previous|prior|above)\s+(?:message|reply|response|answer|plan|step|result))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ReferencesPriorWork();

    /// <summary>A short complaint or correction about the last result: "doesn't work", "still broken", "wrong", "that's not what I meant", "same error".</summary>
    [GeneratedRegex(
        @"\b(?:doesn'?t|does\s+not|didn'?t|did\s+not|isn'?t|is\s+not|won'?t|not)\s+(?:work|working|fixed|right|correct|showing|appear|change|apply|applied|updated?)\b|" +
        @"\b(?:broken|wrong|incorrect|not\s+what\s+i|still\s+(?:fails?|broken|wrong|happens)|same\s+(?:error|result|thing)|nothing\s+(?:happened|changed)|no\s+change|failed|fails)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ShortFeedback();

    /// <summary>"continue where it left off", "pick up where we stopped", "carry on with the rest".</summary>
    [GeneratedRegex(
        @"\b(?:(?:continue|carry\s+on|resume|pick\s+up|keep\s+going|go\s+on)\b.*\b(?:where|from|with\s+the\s+rest|left\s+off|stopped|before)|where\s+(?:it|you|we|they)\s+(?:left|stopped)|left\s+off|the\s+rest)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ContinuationPhrase();

    /// <summary>A short command whose object is a pronoun: "implement it", "fix that", "apply this", "do them".</summary>
    [GeneratedRegex(@"^\w+(?:\s+\w+)?\s+(?:it|this|that|them|those|these)(?:\s+(?:now|too|please|again))?[\s.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex PronounObject();

    private static int CountWords(string text) => WordPattern().Count(text);

    private static bool IsGoAhead(string text) => text.Length <= 80 && GoAheadPattern().IsMatch(text);

    [GeneratedRegex(@"[\p{L}\p{N}_]+")]
    private static partial Regex WordPattern();

    /// <summary>Checks for requested work, including a change following a question.</summary>
    private static bool IsChangeRequest(IEnumerable<string> sentences)
    {
        foreach (var part in sentences)
        {
            var request = RequestText(part);
            if (ChangeVerbPattern().IsMatch(request)) return true;

            var instructional = InstructionalQuestion().IsMatch(request);
            if (ClauseBreak().Split(part).Skip(1).Any(clause =>
                (!instructional || DirectedRequest().IsMatch(clause)) && ChangeVerbPattern().IsMatch(RequestText(clause))))
                return true;
        }
        return false;
    }

    /// <summary>Checks for a clear request for information. Short suggestions and reactions stay in the main chat.</summary>
    private static bool IsQuestion(string message)
    {
        var text = LeadIn().Replace(PolitenessPattern().Replace(message.Trim(), ""), "");
        return InformationRequest().IsMatch(RequestText(text)) ||
            text.EndsWith('?') && YesNoQuestion().IsMatch(text) && !PoliteRequest().IsMatch(text);
    }

    [GeneratedRegex(
        @"^(make|add|fix|change|update|create|remove|delete|rename|refactor|implement|move|replace|improve|" +
        @"redesign|rework|redo|rewrite|build|write|set|use|convert|clean|tweak|adjust|restyle|style|polish|" +
        @"do\s+(?:a|an|the|that|this|it)|apply|have\s+(?:a|an|the|some|another|different|more)|group|sort|filter|display|combine|reorder|highlight|colou?rize|expand|collapse|show(?!\s+me)|optimi[sz]e|speed it up|speed up|simplify|extract|split|merge|install|upgrade|bump|commit|push|run|test|debug|deploy|" +
        @"enable|disable|turn|hide|put|drop|revert|undo|reset|generate|migrate|port|wire|hook|support|" +
        @"allow|prevent|stop|handle|translate|format|resize|center|align|color|colour)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ChangeVerbPattern();

    [GeneratedRegex(@"(?<=[.!?])(?=\s)|[;\r\n]+")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"\s+(?:and|then|also|plus|but)\s+|,\s*")]
    private static partial Regex ClauseBreak();

    [GeneratedRegex(@"^\s*(?:[-*]\s+|\d+[.)]\s+)")]
    private static partial Regex StripListMarker();

    [GeneratedRegex(@"^(?:(?:good|great|nice|perfect|ok(?:ay)?|yes|yep|sure|alright|next(?: is| up)?|then|also|now|first|and|so|well|thanks?|but)\b[\s,:-]*)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadIn();

    [GeneratedRegex(@"^(?:(?:yes|yep|yeah|ok|okay|sure|go ahead|do it|proceed|continue|try again|retry|sounds good|looks good|lgtm|approved?)[\s,.!]*(?:and\s+)?)+[.!]*$", RegexOptions.IgnoreCase)]
    private static partial Regex GoAheadPattern();

    [GeneratedRegex(@"^((please|pls|plz|hey|hmm+|well|so)\b[\s,.!]*)+", RegexOptions.IgnoreCase)]
    private static partial Regex PolitenessPattern();

    [GeneratedRegex(@"^(?:also|and|plus|then|again|still|instead|but|actually|nope|no|not|wait|it|its|it's|that|thats|that's|this|these|those|there|here|same|one more|another|try again|retry|undo|revert|redo)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FollowUpOpener();

    [GeneratedRegex(@"\b(?:still|again|as well|you just|you did|you made|you changed|you added|you wrote|your last|previous|earlier|last change|same issue|same problem)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BackReference();

    [GeneratedRegex(
        @"^(?:(?:what(?!\s+about\b)|why(?!\s+not\b)|how(?!\s+about\b)|where|when|which|who|whom|whose)\s+\w|" +
        @"what(?:'s|s)\s+\w|(?:explain|describe|show\s+me\s+(?:how|where|why|what)|tell\s+me|walk\s+me|summari[sz]e|review|compare|list|find\s+out|check\s+(?:whether|if)|i\s+wonder|know\s+(?:whether|if|why|how|what|where|when|which|who)|any\s+idea\s+why)\s+\w)",
        RegexOptions.IgnoreCase)]
    private static partial Regex InformationRequest();

    [GeneratedRegex(@"^(?:is|are|was|were|does|did|can|could|should|would|will|has|have|am|do)\s+\w+\b", RegexOptions.IgnoreCase)]
    private static partial Regex YesNoQuestion();

    [GeneratedRegex(@"^(?:(?:can|could|would|will)\s+(?:you|we)|(?:should|shall)\s+we|(?:would|could)\s+it\s+be\s+possible\s+to)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PoliteRequest();

    [GeneratedRegex(@"^(?:how\s+(?:do|can|would|should)\s+(?:i|we|you)|(?:explain|describe|show\s+me|tell\s+me)\s+how)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InstructionalQuestion();

    [GeneratedRegex(@"^\s*(?:(?:can|could|would|will)\s+(?:you|we)\s+|please\s+|then\s+|let['’]?s\s+)", RegexOptions.IgnoreCase)]
    private static partial Regex DirectedRequest();

    [GeneratedRegex(
        @"^(?:before\s+(?:editing|implementing|coding|writing\s+code),\s*)?" +
        @"(?:plan\s+(?:the|a|an|this|that|out|how|and|first|before)\b|" +
        @"(?:give|write|draft|propose|prepare|make|create|show|revise|outline)\s+(?:me\s+)?(?:(?:a|an|the|your)\s+)?" +
        @"(?:(?:implementation|migration|deployment|rollout)\s+)?(?:plan|proposal)" +
        @"(?=\s*(?:[.!?]|$)|\s+(?:for|to|of|on|that|with|before|first|and|then)\b))",
        RegexOptions.IgnoreCase)]
    private static partial Regex PlanRequest();

    [GeneratedRegex(@"(?:[,;]\s*|\bbut\s+)plan\s+(?:first|before\s+(?:editing|implementing|coding))\b", RegexOptions.IgnoreCase)]
    private static partial Regex PlanFirst();

    [GeneratedRegex(@"(?:^|[,;.!?\r\n]|\b(?:and|but)\b)\s*(?:please\s+)?(?:(?:do\s+not|don['’]?t)\s+(?:edit|modify|change|implement|write\s+code)(?:\s+(?:anything|any\s+files|the\s+code|yet|at\s+all))*|no\s+(?:edits|changes|implementation)(?:\s+yet)?)(?=\s*(?:[.,;!?\r\n]|$))", RegexOptions.IgnoreCase)]
    private static partial Regex NoEdits();

    [GeneratedRegex(@"\b(?:propose|draft|outline|sketch)\s+(?:(?:a|an|the)\s+)?(?:design|approach|strategy)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DesignRequest();

    private const string ProjectAreas = @"(?:services?|modules?|projects?|applications?)";

    [GeneratedRegex(
        @"^(?:re-?write|re-?architect|overhaul|refactor|redesign|convert|restructure|migrate|port|move|run\s+(?:a|the)\s+migration)\b" +
        @"(?:\s+(?:all|every)\s+" + ProjectAreas + @"|.*\b(?:(?:whole|entire)\s+" +
        @"(?:app(?:lication)?|project|system|backend|frontend|code\s?base)|all\s+functionality|across\s+(?:all|every)\s+(?:" +
        ProjectAreas + @"|files)))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ProjectWideChange();

    /// <summary>The message as it is judged: IDE and browser wrappers, image markers, code fences and links removed.</summary>
    private static string Normalize(string message)
    {
        var text = message;
        text = IdeWrapper().Replace(text, " ");
        text = CodeFence().Replace(text, " ");
        text = InlineCode().Replace(text, "code");
        text = ImageMarker().Replace(text, " ");
        text = Link().Replace(text, "link");
        return text.Trim();
    }

    [GeneratedRegex(@"<(?<tag>ide_[a-z_]+|browser_instruction|system-reminder)>.*?</\k<tag>>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex IdeWrapper();

    [GeneratedRegex(@"```.*?(```|$)", RegexOptions.Singleline)]
    private static partial Regex CodeFence();

    [GeneratedRegex(@"`[^`\r\n]+`")]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"\[(?:Image|File|Attachment)\s*#?\d*\]", RegexOptions.IgnoreCase)]
    private static partial Regex ImageMarker();

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex Link();
}
