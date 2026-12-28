using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIDashboards.Core;

/// <summary>Builds the plain-language rule from the definition, so it cannot disagree with the query.</summary>
public static partial class RuleText
{
    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex WordBreak();

    public static string Words(string field)
    {
        var dot = field.IndexOf('.');
        var text = dot < 0 ? Split(field) : $"{Split(field[..dot])} {Split(field[(dot + 1)..])}";
        return string.Join(' ', text.Split(' ').Select(word => word == "cust" ? "customer" : word));

        static string Split(string name) =>
            WordBreak().Replace(name, " ").Replace('_', ' ').ToLowerInvariant().Replace(" id", "");
    }

    /// <param name="labels">Readable names for status codes, keyed by field then code.</param>
    public static string Build(CardDefinition card, IReadOnlyDictionary<string, Dictionary<string, string>>? labels = null)
    {
        var parts = new List<string>();
        var subject = card.Noun;

        if (card.Measures.FirstOrDefault(m => m.Fn is "sum" or "avg") is { } measure && card.Kind is CardKind.Bar or CardKind.Line)
            subject = $"{(measure.Fn == "sum" ? "Total" : "Average")} {Words(measure.Of!)} of {card.Noun.ToLowerInvariant()}";

        if (card.GroupBy is { } group)
            subject += $" by {(group.Bucket ?? Words(group.Field))}";

        foreach (var filter in card.Filters) parts.Add(Describe(filter, card, labels));

        var rule = parts.Count == 0 ? subject : $"{subject} where {Join(parts, "and")}";
        if (card.Currency is not null) rule += ". Each currency is shown separately";
        if (card.Limit is { } limit) rule += $". Top {limit} only";
        if (card.Watch is not null) rule += $". {Watched(card)}";
        return rule + ".";
    }

    /// <summary>When a watched card shows itself.</summary>
    public static string Watched(CardDefinition card)
    {
        var watch = card.Watch!;
        var what = watch.Per is null ? Words(card.Measures[0].Name) : $"{Words(card.Measures[0].Name)} for each {Words(watch.Per)}";
        return $"Shown when the last whole month's {what} is {watch.Percent}% or more " +
               $"{(watch.Bad == "up" ? "higher" : "lower")} than the average of the three months before";
    }

    /// <summary>One condition of a card in plain words.</summary>
    public static string Condition(Filter filter, CardDefinition card, IReadOnlyDictionary<string, Dictionary<string, string>>? labels = null) =>
        Describe(filter, card, labels);

    private static string Describe(Filter filter, CardDefinition card, IReadOnlyDictionary<string, Dictionary<string, string>>? labels)
    {
        if (filter.Any is not null) return "(" + Join(filter.Any.Select(f => Describe(f, card, labels)).ToList(), "or") + ")";

        var field = filter.Field!;
        var name = $"the {Words(field)}";
        if (card.Computed.FirstOrDefault(c => c.Name == field) is { } computed)
            name += $" ({string.Join(" ", computed.Expr.Select(t => t switch { "-" => "minus", "+" => "plus", "*" => "times", _ => Operand(t, card) }))})";

        var value = filter.Value;
        if (value is { ValueKind: JsonValueKind.True or JsonValueKind.False } flag)
        {
            var yes = flag.GetBoolean() == (filter.Op == "=");
            var label = Words(field);
            var dot = field.Contains('.') ? $"the {Words(field[..field.IndexOf('.')])}" : "it";
            var mark = Words(field[(field.IndexOf('.') + 1)..]).Replace("is ", "");
            return $"{dot} is {(yes ? "" : "not ")}marked as {mark}";
        }

        string Show(JsonElement v) =>
            labels is not null && labels.TryGetValue(field, out var map) && map.TryGetValue(v.ToString(), out var label)
                ? $"\"{label}\""
                : v.ValueKind == JsonValueKind.String ? $"\"{v.GetString()}\""
                : v.GetDecimal().ToString("0.####", CultureInfo.InvariantCulture);

        string Target()
        {
            var v = value!.Value;
            if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("field", out var other)) return $"the {Words(other.GetString()!)}";
            if (DateToken.TryRead(v) is { } token) return Date(token);
            return Show(v);
        }

        return filter.Op switch
        {
            "isNull" => $"{name} is empty",
            "notNull" => $"{name} is filled in",
            "in" => $"{name} is {Join(value!.Value.EnumerateArray().Select(Show).ToList(), "or")}",
            "notIn" => $"{name} is not {Join(value!.Value.EnumerateArray().Select(Show).ToList(), "or")}",
            "=" => $"{name} is {Target()}",
            "!=" => $"{name} is not {Target()}",
            "<" => $"{name} is {(IsDate(value) ? "before" : "below")} {Target()}",
            "<=" => $"{name} is {(IsDate(value) ? "on or before" : "at most")} {Target()}",
            ">" => $"{name} is {(IsDate(value) ? "after" : "above")} {Target()}",
            ">=" => $"{name} is {(IsDate(value) ? "on or after" : "at least")} {Target()}",
            _ => throw new InvalidOperationException($"Unknown comparison '{filter.Op}'."),
        };
    }

    private static string Operand(string token, CardDefinition card) =>
        card.Related.Any(r => r.Name == token) ? $"total {Words(token)}" : Words(token);

    private static bool IsDate(JsonElement? value) => value is { } v && DateToken.TryRead(v) is not null;

    private static string Date(DateToken token)
    {
        var text = token.Date switch
        {
            "today" => "today",
            "startOfMonth" => "the start of this month",
            _ => "the start of this financial year",
        };
        if (token.OffsetMonths < 0) text += $" minus {-token.OffsetMonths} months";
        if (token.OffsetMonths > 0) text += $" plus {token.OffsetMonths} months";
        if (token.OffsetDays < 0) text += $" minus {-token.OffsetDays} days";
        if (token.OffsetDays > 0) text += $" plus {token.OffsetDays} days";
        return text;
    }

    private static string Join(List<string> items, string word) => items.Count switch
    {
        1 => items[0],
        _ => $"{string.Join(", ", items.Take(items.Count - 1))} {word} {items[^1]}",
    };
}
