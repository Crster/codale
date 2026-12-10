using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Codale.Core.Helper;

namespace Codale.Agents.Providers;

/// <summary>
/// Every model a custom endpoint lists on its <c>GET /models</c> (OpenAI-compatible base URL, or the Anthropic-compatible one's
/// <c>/v1/models</c> when there is no OpenAI one). Answers are kept for a few minutes per endpoint and key, so the agent cards
/// in Settings, which all ask at once, share one request.
/// </summary>
public sealed class ProviderModelCatalog(HttpMessageHandler? handler = null)
{
    /// <summary>The models listed, with the context window an entry publishes; or why the list could not be read.</summary>
    public sealed record Result(IReadOnlyList<(string Id, int? ContextWindow)> Models, string? Error)
    {
        /// <summary>The endpoint has no model list at all (an Anthropic-compatible one answering 404), as opposed to a failed request.</summary>
        public bool Unlisted { get; init; }
    }

    public static ProviderModelCatalog Shared { get; } = new();

    /// <summary>How long a listed catalogue is reused. A failure is never kept, so the next ask tries again.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http = handler is null
        ? new() { Timeout = TimeSpan.FromSeconds(10) }
        : new(handler) { Timeout = TimeSpan.FromSeconds(10) };

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, Task<Result> List)> _cache = new(StringComparer.Ordinal);

    /// <summary>
    /// The endpoint's models. <paramref name="fresh"/> skips the kept answer (after the endpoint was edited, or on a retry).
    /// An account profile, or one with no base URL, lists nothing.
    /// </summary>
    public Task<Result> ListAsync(ByokProvider provider, bool fresh = false)
    {
        if (provider.IsAccount || Url(provider) is not { } url) return Task.FromResult(new Result([], null));

        // The key is hashed: the cache never holds it in the clear.
        var key = url + "|" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(provider.ApiKey ?? "")));
        var now = DateTimeOffset.UtcNow;
        if (!fresh && _cache.TryGetValue(key, out var kept) && now - kept.At < CacheFor &&
            (!kept.List.IsCompleted || kept.List.Result.Error is null))
            return kept.List;

        var list = FetchAsync(provider, url);
        _cache[key] = (now, list);
        return list;
    }

    private static string? Url(ByokProvider provider)
    {
        if (!string.IsNullOrWhiteSpace(provider.BaseUrl)) return provider.BaseUrl.Trim().TrimEnd('/') + "/models";
        if (string.IsNullOrWhiteSpace(provider.AnthropicBaseUrl)) return null;
        var root = provider.AnthropicBaseUrl.Trim().TrimEnd('/');
        return root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root + "/models" : root + "/v1/models";
    }

    private async Task<Result> FetchAsync(ByokProvider provider, string url)
    {
        var anthropicOnly = string.IsNullOrWhiteSpace(provider.BaseUrl);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (provider.ApiKey is { Length: > 0 } apiKey)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                if (anthropicOnly)
                {
                    request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                    request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                }
            }

            using var response = await _http.SendAsync(request).ConfigureAwait(false);
            if (anthropicOnly && response.StatusCode == HttpStatusCode.NotFound)
                return new([], "This endpoint did not provide a model list. Enter a model ID supported by your provider.") { Unlisted = true };

            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(body);
            var models = OpenAiModelParser.ReadModels(doc.RootElement);
            if (models.Count > 0) return new(models, null);

            // Some gateways answer 200 with an error envelope ({"code":401,"msg":...}).
            var detail = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("msg", out var msg)
                ? msg.GetString() : "no models in the response";
            return new([], $"Could not list models: {detail}");
        }
        catch (Exception e)
        {
            // Any failure (network, a bad URL, a body that is not JSON) only means no list: the caller keeps what it has.
            return new([], $"Could not list models: {e.Message}");
        }
    }
}
