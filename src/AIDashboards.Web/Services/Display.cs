using System.Globalization;
using AIDashboards.Core;

namespace AIDashboards.Web.Services;

public static class Display
{
    public static string Number(decimal value) =>
        value.ToString(value == Math.Truncate(value) ? "N0" : "N2", CultureInfo.InvariantCulture);

    public static string Money(string? currency, decimal value) =>
        currency is null ? Number(value) : $"{currency} {value.ToString("N2", CultureInfo.InvariantCulture)}";

    /// <summary>The money on a card: its first total that is not a count, or the number of items.</summary>
    public static decimal Amount(CardDefinition card, SummaryRow row) =>
        card.Measures.FirstOrDefault(m => m.Fn is not ("count" or "countDistinct")) is { } measure
            ? row.Measures.GetValueOrDefault(measure.Name) ?? 0
            : row.Count;

    /// <summary>False for a card that only counts, so a count is never shown as money.</summary>
    public static bool HasAmount(CardDefinition card) => card.Measures.Any(m => m.Fn is not ("count" or "countDistinct"));

    /// <summary>What the dashboard is ranked by. Currencies are not added together, so the largest one counts.</summary>
    public static decimal AtRisk(CardDefinition card, CardResult result)
    {
        if (card.MoneyMeasure() is not { } money) return 0;
        // For a watched total, what is at risk is the distance from the usual level.
        if (card.Watch is { } watch)
            return watch.Per is null
                ? result.Changes?.Where(c => c.Worse).Select(c => Math.Abs(c.Now - c.Usual)).DefaultIfEmpty().Max() ?? 0
                : 0;
        return result.Summary.Select(r => r.Measures.GetValueOrDefault(money.Name) ?? 0).DefaultIfEmpty().Max();
    }

    /// <summary>A rate made of two totals reads as a percentage; a total for each item reads as a number.</summary>
    public static string Watched(CardDefinition card, decimal value) =>
        card.Measures.FirstOrDefault(m => m.Name == card.Watch?.Per) is { Fn: not ("count" or "countDistinct") }
            ? $"{(value * 100).ToString("0.#", CultureInfo.InvariantCulture)}%"
            : Number(Math.Round(value, 2));

    /// <summary>"Returns down to 4% in Nov 2026, usually 9%".</summary>
    public static string Describe(CardDefinition card, Change change)
    {
        var month = DateOnly.ParseExact(change.Month, "yyyy-MM", CultureInfo.InvariantCulture)
            .ToString("MMM yyyy", CultureInfo.InvariantCulture);
        var currency = change.Currency is null ? "" : $"{change.Currency} ";
        var direction = change.Now > change.Usual ? "up" : change.Now < change.Usual ? "down" : "level";
        return $"{month}: {currency}{Watched(card, change.Now)}, {direction} from a usual {Watched(card, change.Usual)}";
    }

    public static string Kind(CardCategory category) => category switch
    {
        CardCategory.OverdueMoney => "Money overdue",
        CardCategory.OverdueWork => "Work overdue",
        CardCategory.WaitingWork => "Work waiting",
        CardCategory.LowStock => "Stock running low",
        CardCategory.GettingWorse => "Getting worse",
        _ => "How business is going",
    };

    public static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>A column of the records in words.</summary>
    public static string Heading(string column)
    {
        var dot = column.IndexOf('.');
        var leaf = dot < 0 || column[(dot + 1)..] == "Name" ? column : column[(dot + 1)..];
        return Capital(RuleText.Words(leaf));
    }

    public static string Cell(object? value) => value switch
    {
        null => "",
        double number => Number(Math.Round((decimal)number, 4)),
        decimal number => Number(Math.Round(number, 4)),
        long number => number.ToString(CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    public static string? OldestAge(CardResult result, DateOnly today)
    {
        if (result.OldestItem is not { } oldest) return null;
        var days = today.DayNumber - oldest.DayNumber;
        return days switch { <= 0 => "Oldest: today", 1 => "Oldest: 1 day", _ => $"Oldest: {days} days" };
    }

    /// <summary>
    /// The last whole month against the one before. The month still running is left out, as it would
    /// always look like a fall. Null when the chart is not by month or has too little to compare.
    /// </summary>
    public static (string Text, bool Up)? Trend(CardDefinition card, (string[] Labels, double[] Values) points, DateOnly today)
    {
        if (card.GroupBy?.Bucket != "month") return null;
        var count = points.Labels.Length;
        var running = today.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (count > 0 && (points.Labels[^1].EndsWith("(so far)", StringComparison.Ordinal) || points.Labels[^1] == running)) count--;
        if (count < 2) return null;
        var (before, last) = (points.Values[count - 2], points.Values[count - 1]);
        if (before <= 0 || before == last) return null;
        var percent = Math.Round(Math.Abs(last - before) / before * 100);
        var up = last > before;
        return ($"{(up ? "▲ Up" : "▼ Down")} {percent:0}%: {points.Labels[count - 1]} against {points.Labels[count - 2]}", up);
    }

    /// <summary>
    /// Chart points for one currency. Month charts get every month from the first filter date to today,
    /// so a month with no sales shows as zero instead of vanishing.
    /// </summary>
    public static (string[] Labels, double[] Values) Points(CardDefinition card, CardResult result, string? currency, DateOnly today)
    {
        var points = result.Series.Where(p => p.Currency == currency).ToList();
        var from = card.Filters.FirstOrDefault(f => f.Field == card.GroupBy?.Field && f.Op == ">=")?.Value;
        if (card.GroupBy?.Bucket != "month" || from is not { } value || DateToken.TryRead(value) is not { } token)
            return (points.Select(p => p.Label).ToArray(), points.Select(p => (double)p.Value).ToArray());

        // Results saved before date charts stopped being split can hold a month more than once.
        var byMonth = points.GroupBy(p => p.Label).ToDictionary(g => g.Key, g => g.Sum(p => (double)p.Value));
        var labels = new List<string>();
        var values = new List<double>();
        var month = token.Resolve(today, 1);
        for (month = new DateOnly(month.Year, month.Month, 1); month <= today; month = month.AddMonths(1))
        {
            var current = month.Year == today.Year && month.Month == today.Month;
            labels.Add(month.ToString("MMM", CultureInfo.InvariantCulture) + (current ? " (so far)" : ""));
            values.Add(byMonth.GetValueOrDefault(month.ToString("yyyy-MM", CultureInfo.InvariantCulture)));
        }
        return (labels.ToArray(), values.ToArray());
    }
}
