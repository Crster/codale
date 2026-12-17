using System.Globalization;
using System.Text.Json;
using Codale.Core.Agents;

namespace Codale.Core.Helper;

public sealed record ProviderModelMetadata(string Id, int? ContextWindow, ModelTokenPricing? Pricing = null);

/// <summary>Published USD rates per token.</summary>
public sealed record ModelTokenPricing(decimal Input, decimal Output, decimal? CacheRead = null, decimal? CacheWrite = null)
{
    public static ModelTokenPricing StandardEstimate { get; } = new(2m / 1_000_000m, 10m / 1_000_000m);

    public decimal Estimate(UsageSnapshot usage) =>
        usage.InputTokens * Input + usage.OutputTokens * Output +
        usage.CacheReadInputTokens * (CacheRead ?? Input) + usage.CacheCreationInputTokens * (CacheWrite ?? Input);
}

/// <summary>
/// Parses model lists from OpenAI-compatible and Anthropic-compatible /models endpoints,
/// extracting model IDs and context length metadata when available.
/// </summary>
public static class OpenAiModelParser
{
    private static readonly string[] ArrayProperties = ["data", "models", "result"];
    private static readonly string[] IdProperties = ["id", "slug", "model", "name"];
    private static readonly string[] ContextProperties =
    [
        "context_length",
        "context_window",
        "contextWindow",
        "max_model_len",
        "max_input_tokens",
    ];

    /// <summary>
    /// Models from an OpenAI-style list, including context metadata when the endpoint publishes it.
    /// Supports envelopes (data, models, result, data.data) or a bare array.
    /// </summary>
    public static List<ProviderModelMetadata> ReadModels(JsonElement root)
    {
        static JsonElement? FindArray(JsonElement e, int depth = 0)
        {
            if (e.ValueKind == JsonValueKind.Array)
            {
                return e;
            }

            if (e.ValueKind != JsonValueKind.Object || depth > 2)
            {
                return null;
            }

            foreach (var name in ArrayProperties)
            {
                if (e.TryGetProperty(name, out var inner) && FindArray(inner, depth + 1) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        if (FindArray(root) is not { } array)
        {
            return [];
        }

        static ProviderModelMetadata Model(JsonElement model)
        {
            if (model.ValueKind == JsonValueKind.String)
            {
                var str = model.GetString()?.Trim() ?? "";
                return new(str, null);
            }

            string id = "";
            foreach (var key in IdProperties)
            {
                if (model.ValueKind == JsonValueKind.Object &&
                    model.TryGetProperty(key, out var value) &&
                    value.ValueKind == JsonValueKind.String)
                {
                    id = value.GetString()?.Trim() ?? "";
                    if (id.Length > 0)
                    {
                        break;
                    }
                }
            }

            int? window = null;
            foreach (var key in ContextProperties)
            {
                if (model.ValueKind == JsonValueKind.Object &&
                    model.TryGetProperty(key, out var value))
                {
                    if (value.ValueKind == JsonValueKind.Number &&
                        value.TryGetInt32(out var parsed) && parsed > 0)
                    {
                        window = parsed;
                        break;
                    }

                    if (value.ValueKind == JsonValueKind.String &&
                        int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var strParsed) && strParsed > 0)
                    {
                        window = strParsed;
                        break;
                    }
                }
            }

            return new(id, window, ReadPricing(model));
        }

        return [.. array
            .EnumerateArray()
            .Select(Model)
            .Where(model => model.Id.Length > 0)
            .GroupBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase)];
    }

    private static ModelTokenPricing? ReadPricing(JsonElement model)
    {
        if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty("pricing", out var rates)
            || rates.ValueKind != JsonValueKind.Object)
            return null;

        return ReadRate(rates, "prompt") is { } input && ReadRate(rates, "completion") is { } output
            ? new(input, output, ReadRate(rates, "input_cache_read"), ReadRate(rates, "input_cache_write"))
            : null;
    }

    private static decimal? ReadRate(JsonElement rates, string key)
    {
        if (!rates.TryGetProperty(key, out var rate)) return null;
        var amount = rate.ValueKind switch
        {
            JsonValueKind.Number when rate.TryGetDecimal(out var number) => number,
            JsonValueKind.String when decimal.TryParse(rate.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) => value,
            _ => -1,
        };
        return amount >= 0 && amount <= decimal.MaxValue / (4m * int.MaxValue) ? amount : null;
    }
}
