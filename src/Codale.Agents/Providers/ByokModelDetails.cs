using Codale.Core.Helper;

namespace Codale.Agents.Providers;

public sealed record ByokModelDetails(int? ConfiguredContextWindow, int? ReferenceContextWindow,
    ModelTokenPricing Pricing, string PricingBasis)
{
    // OpenAI standard short-context rates per million tokens and published context windows.
    // https://developers.openai.com/api/docs/models
    // https://developers.openai.com/api/docs/pricing
    private static ModelTokenPricing? ReferencePricing(string? model) => model?.Trim().ToLowerInvariant() switch
    {
        "gpt-6.3-astra" => PerMillion(8, 40, 0.40m, 10),
        "gpt-6.2-sol" => PerMillion(2, 10, 0.10m, 2.50m),
        "gpt-6.1-terra" => PerMillion(1, 5, 0.05m, 1.25m),
        "gpt-6-luna" => PerMillion(0.10m, 0.50m, 0.01m, 0.125m),
        _ => null,
    };

    private static ModelTokenPricing PerMillion(decimal input, decimal output, decimal cacheRead, decimal cacheWrite) =>
        new(input / 1_000_000m, output / 1_000_000m, cacheRead / 1_000_000m, cacheWrite / 1_000_000m);

    public static ByokModelDetails Resolve(ByokProvider provider, string? model, ProviderModelMetadata? listed)
    {
        var configured = provider.OverrideFor(model);
        var context = configured?.ContextWindow is > 0 and int window ? window : listed?.ContextWindow;
        var reference = ReferencePricing(model);
        var referenceContext = reference is null || context is not null ? (int?)null : 1_050_000;

        if (configured?.Pricing is { } manual)
            return new(context, referenceContext, manual, "Estimate using your rates");
        if (listed?.Pricing is { } endpoint)
            return new(context, referenceContext, endpoint, "Estimate using provider rates");
        if (reference is not null)
            return new(context, referenceContext, reference, "Estimate using standard short-context list rates");
        return new(context, referenceContext, ModelTokenPricing.StandardEstimate, "Estimate at $2 input / $10 output per 1M tokens");
    }
}
