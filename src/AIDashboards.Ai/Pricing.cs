namespace AIDashboards.Ai;

/// <summary>
/// List prices in US dollars per million tokens, for an estimate only. The provider's bill is what counts:
/// discounts, long requests, taxes and price changes are not known here.
/// </summary>
public static class Pricing
{
    private static readonly (string Model, decimal In, decimal Out)[] Prices =
    [
        ("claude-fable-5-2", 8m, 40m), ("claude-opus-5-6", 4m, 20m), ("claude-sonnet-5-6", 2m, 10m),
        ("claude-haiku-5-5", 0.1m, 0.5m), ("claude-opus-4-8", 5m, 25m), ("claude-sonnet-5", 2m, 10m),
        ("gpt-6.3-astra", 8m, 40m), ("gpt-6.2-sol", 2m, 10m), ("gpt-6.1-terra", 1m, 5m), ("gpt-6-luna", 0.1m, 0.5m),
    ];

    /// <summary>Null for a model that is not listed: no figure is better than a wrong one.</summary>
    public static decimal? Cost(string model, long inputTokens, long outputTokens)
    {
        // A reply can name a dated copy of the model ("-2026..."), but not a later version of it ("-5").
        foreach (var (name, input, output) in Prices)
            if (model == name || (model.StartsWith(name + "-") && model.Length > name.Length + 4))
                return (inputTokens * input + outputTokens * output) / 1_000_000m;
        return null;
    }
}
