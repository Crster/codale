using System.Net.Http.Headers;
using System.Text.Json;

using Codale.Core.Agents;

namespace Codale.Agents.Claude;

/// <summary>
/// Reads the subscription usage the CLI signed in with, without a turn. The CLI only reports
/// it as a <c>rate_limit_event</c> while a turn runs, so the status bar would stay empty until
/// the first message; this asks the same usage endpoint the CLI's own <c>/usage</c> reads.
/// </summary>
public static class ClaudeUsageClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>The current windows, or null when not signed in with a subscription or the call fails.</summary>
    /// <param name="claudeHome">
    /// The account folder whose sign-in to use: Codale's own (the default) for a chat, or
    /// <see cref="CodaleAccount.UserClaudeHome"/> for a CLI in a terminal, which may be another account.
    /// </param>
    public static async Task<RateLimitSnapshot?> FetchAsync(string? claudeHome = null, CancellationToken ct = default)
    {
        try
        {
            var token = ReadAccessToken(claudeHome ?? CodaleAccount.ClaudeHome);
            if (token is null)
            {
                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("anthropic-beta", "oauth-2025-04-20");
            // The endpoint serves Claude Code; without its user agent it rate-limits or refuses the call.
            request.Headers.TryAddWithoutValidation("User-Agent", "claude-code/2.1.0");

            using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return Parse(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TaskCanceledException
                                       or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Maps the endpoint's reply (utilization 0-100, ISO reset times) onto a snapshot (0-1). The status
    /// line's <c>rate_limits</c> has the same windows as used_percentage and epoch-second resets.
    /// </summary>
    internal static RateLimitSnapshot? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var (fiveHour, fiveHourReset) = Window(root, "five_hour");
        var (sevenDay, sevenDayReset) = Window(root, "seven_day");
        return fiveHour is null && sevenDay is null
            ? null
            : new RateLimitSnapshot
        {
            FiveHourUtilization = fiveHour,
            FiveHourResetsAt = fiveHourReset,
            SevenDayUtilization = sevenDay,
            SevenDayResetsAt = sevenDayReset,
        };
    }

    private static (double? Utilization, DateTimeOffset? ResetsAt) Window(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        double? utilization =
            window.TryGetProperty("utilization", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetDouble() :
            window.TryGetProperty("used_percentage", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() :
            null;
        return (utilization is { } percent ? Math.Clamp(percent, 0, 100) / 100 : null, ResetTime(window));
    }

    private static DateTimeOffset? ResetTime(JsonElement window)
    {
        if (!window.TryGetProperty("resets_at", out var r))
        {
            return null;
        }

        if (r.ValueKind == JsonValueKind.String)
        {
            return DateTimeOffset.TryParse(r.GetString(), out var at) ? at
                : long.TryParse(r.GetString(), out var text) ? FromEpoch(text) : null;
        }

        return r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var number) ? FromEpoch(number) : null;
    }

    // Seconds, or milliseconds once the number is too large to be seconds.
    private static DateTimeOffset FromEpoch(long value) =>
        value > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(value) : DateTimeOffset.FromUnixTimeSeconds(value);

    private static string? ReadAccessToken(string claudeHome)
    {
        var path = Path.Combine(claudeHome, ".credentials.json");
        if (!File.Exists(path))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) &&
               oauth.ValueKind == JsonValueKind.Object &&
               oauth.TryGetProperty("accessToken", out var token) &&
               token.ValueKind == JsonValueKind.String
            ? token.GetString()
            : null;
    }
}