using System.Text.Json;

namespace AIDashboards.Core;

/// <summary>A number in a card's rule that is a judgement, such as how many days make an order stuck.</summary>
public sealed record CardLimit(string Key, string Label, decimal Value);

/// <summary>Finds those numbers and changes them, without asking the AI.</summary>
public static class Limits
{
    public static List<CardLimit> Of(CardDefinition card)
    {
        var limits = new List<CardLimit>();
        for (var i = 0; i < card.Filters.Count; i++)
        {
            var filter = card.Filters[i];
            if (filter is not { Field: { } field, Value: { } value } || filter.Op is not ("<" or "<=" or ">" or ">=")) continue;
            var name = RuleText.Words(field);
            if (value.ValueKind == JsonValueKind.Number)
                limits.Add(new CardLimit($"f{i}", $"{Capital(name)} must be {(filter.Op[0] == '<' ? "below" : "above")}", value.GetDecimal()));
            else if (DateToken.TryRead(value) is { Date: "today", OffsetDays: not 0 } date)
                limits.Add(new CardLimit($"f{i}", date.OffsetDays < 0
                    ? $"Days since the {name} before it counts"
                    : $"Days ahead to look at the {name}", Math.Abs(date.OffsetDays)));
        }
        if (card.Watch is { } watch)
            limits.Add(new CardLimit("watch", $"Show when it is {(watch.Bad == "up" ? "higher" : "lower")} than usual by (percent)", watch.Percent));
        return limits;

        static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>The card with one limit changed. Null when the card has no such limit or the number is unusable.</summary>
    public static CardDefinition? With(CardDefinition card, string key, decimal number)
    {
        if (Of(card).All(l => l.Key != key) || Math.Abs(number) > 1_000_000_000) return null;
        if (key == "watch")
            return number is < 1 or > 500 ? null : card with { Watch = card.Watch! with { Percent = (int)number } };

        var index = int.Parse(key[1..], System.Globalization.CultureInfo.InvariantCulture);
        var filter = card.Filters[index];
        object value = number;
        if (DateToken.TryRead(filter.Value!.Value) is { } date)
        {
            if (number is < 1 or > 3650) return null;
            value = date with { OffsetDays = (int)number * Math.Sign(date.OffsetDays) };
        }
        var filters = card.Filters.ToList();
        filters[index] = filter with { Value = JsonSerializer.SerializeToElement(value, CardDefinition.Json) };
        return card with { Filters = filters };
    }
}
