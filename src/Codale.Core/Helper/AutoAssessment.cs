using System.Text.RegularExpressions;

namespace Codale.Core.Helper;

/// <summary>The locally chosen mode and optional metadata about the turn.</summary>
public sealed record AutoAssessment
{
    public RouteIntent Intent { get; init; } = RouteIntent.Act;
    public string Topic { get; init; } = "current";
    public string Configuration { get; init; } = "none";
    public double Confidence { get; init; }
    public string Source { get; init; } = "Local";
    public IReadOnlyDictionary<string, string> FieldSources { get; init; } = new Dictionary<string, string>();

    public static AutoAssessment Local(RouteDecision route)
    {
        var preference = Regex.IsMatch(route.Text, @"\b(remember|i prefer|always use|never use|from now on)\b", RegexOptions.IgnoreCase);
        var configuration = Regex.IsMatch(route.Text, @"\b(configure|configuration|settings?|default model|default tier)\b", RegexOptions.IgnoreCase);
        return new()
        {
            Intent = route.Intent,
            Configuration = preference && configuration ? "both" : preference ? "preference" : configuration ? "configuration" : "none",
            Confidence = route.Confident ? 1 : 0,
        };
    }
}
