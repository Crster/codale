using System.Net.Http.Headers;
using System.Text.Json;

using Codale.Core.Agents;

namespace Codale.Agents.Codex;

/// <summary>
/// Reads the ChatGPT plan's Codex rate limits without a turn, from the backend the Codex apps use.
/// The rollout file only carries them after the session's first request, and only for that session.
/// </summary>
public static class CodexUsageClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>The current windows, or null when not signed in with ChatGPT or the call fails.</summary>
    /// <param name="codexHome">The Codex folder whose <c>auth.json</c> holds the sign-in.</param>
    public static async Task<RateLimitSnapshot?> FetchAsync(string codexHome, CancellationToken ct = default)
    {
        try
        {
            if (ReadTokens(codexHome) is not { } tokens)
            {
                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
            request.Headers.TryAddWithoutValidation("User-Agent", "codex-cli");
            if (tokens.AccountId is { Length: > 0 } account)
            {
                request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", account);
            }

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
    /// <c>rate_limit.primary_window</c> / <c>secondary_window</c>: used_percent, limit_window_seconds and
    /// reset_at (epoch seconds). The five-hour window is the one at or under ten hours, the long one beyond.
    /// </summary>
    internal static RateLimitSnapshot? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("rate_limit", out var limit) || limit.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var snapshot = new RateLimitSnapshot();
        var any = false;
        foreach (var name in new[] { "primary_window", "secondary_window" })
        {
            if (!limit.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object ||
                !window.TryGetProperty("used_percent", out var used) || !used.TryGetDouble(out var percent))
            {
                continue;
            }

            var minutes = window.TryGetProperty("limit_window_seconds", out var s) && s.TryGetInt64(out var seconds)
                ? (int)Math.Ceiling(seconds / 60.0)
                : 300;
            DateTimeOffset? resetsAt = window.TryGetProperty("reset_at", out var r) && r.TryGetInt64(out var at)
                ? DateTimeOffset.FromUnixTimeSeconds(at)
                : null;
            var utilization = Math.Clamp(percent, 0, 100) / 100;

            snapshot = minutes > 600
                ? snapshot with { SevenDayUtilization = utilization, SevenDayResetsAt = resetsAt, LongWindowMins = minutes }
                : snapshot with { FiveHourUtilization = utilization, FiveHourResetsAt = resetsAt };
            any = true;
        }

        return any ? snapshot : null;
    }

    private static (string AccessToken, string? AccountId)? ReadTokens(string codexHome)
    {
        var path = Path.Combine(codexHome, "auth.json");
        if (!File.Exists(path))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Object ||
            !tokens.TryGetProperty("access_token", out var access) || access.ValueKind != JsonValueKind.String ||
            access.GetString() is not { Length: > 0 } token)
        {
            return null;
        }

        var account = tokens.TryGetProperty("account_id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        return (token, account);
    }
}
