using Codale.Core.Helper;
using Codale.Core.Features;

namespace Codale.Agents.Providers;

/// <summary>Decision and General classify metadata independently of the locally selected mode.</summary>
public static class AutoDecisions
{
    public const double MinimumConfidence = 0.6;
    public static Dictionary<string, SmartQuestion> Questions() => new()
    {
        ["configuration"] = SmartQuestion.Choice("Does the user request configuration changes or state a durable preference?", new Dictionary<string, string>
        { ["none"] = "Neither", ["configuration"] = "Explicit configuration request", ["preference"] = "Durable user preference", ["both"] = "Both" }),
    };

    public static SmartQuestion SessionQuestion(IReadOnlyList<FeatureInfo> sessions, string currentId)
    {
        var options = new Dictionary<string, string>((IReadOnlyDictionary<string, string>)SmartDecisions.SessionQuestion(sessions, currentId).Criteria!);
        options[SmartDecisions.Current] = "Continues the current topic, feedback, an approval, or a follow-up question about the last reply";
        options[SmartDecisions.New] = "A different topic, question or action, not covered by any listed session";
        return SmartQuestion.Choice("Where does this message belong? Consider topic independently of whether it is a question or action. " +
            "Use the current conversation for contextual follow-ups; suggest another session only when its subject clearly matches. Unsure: current.", options);
    }

    public static AutoAssessment Merge(AutoAssessment local, IReadOnlyDictionary<string, SmartDecision>? answers,
        IReadOnlyDictionary<string, SmartQuestion> questions, string source, out HashSet<string> resolved)
    {
        resolved = [];
        if (answers is null) return local;
        var result = local;
        var confidences = new List<double>();
        foreach (var (key, question) in questions)
        {
            if (!answers.TryGetValue(key, out var answer) || answer.Type != "choice" || answer.Choice is not { } choice ||
                !double.IsFinite(answer.Certainty) || answer.Certainty is < MinimumConfidence or > 1 || question.Criteria is not IReadOnlyDictionary<string, string> choices || !choices.ContainsKey(choice)) continue;
            resolved.Add(key);
            confidences.Add(answer.Certainty);
            result = key switch
            {
                "configuration" => result with { Configuration = choice },
                "session" => result with { Topic = choice },
                _ => result,
            };
        }
        var fieldSources = new Dictionary<string, string>(local.FieldSources);
        foreach (var key in resolved) fieldSources[key] = source;
        return resolved.Count == 0 ? result : result with { Source = source, FieldSources = fieldSources,
            Confidence = local.FieldSources.Count == 0 ? confidences.Min() : Math.Min(local.Confidence, confidences.Min()) };
    }
}
