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

    /// <summary>"3 more than a week ago", or null when it is the same or not known.</summary>
    public static string? SinceLastWeek(DashboardCard card) => card.MoreThanLastWeek switch
    {
        null or 0 => null,
        > 0 and var more => $"{more:N0} more than a week ago",
        var fewer => $"{-fewer:N0} fewer than a week ago",
    };

    /// <summary>"From 12 on 3 Dec to 21 now", for one line of a card's history.</summary>
    public static string Moved(CardHistory history)
    {
        string Text(decimal value) => history.IsMoney ? Money(history.Currency, value) : Number(value);
        var (first, last) = (history.Days[0], history.Days[^1]);
        var since = first.Day.ToString("d MMM", CultureInfo.InvariantCulture);
        return first.Value == last.Value ? $"{Text(last.Value)}, the same as on {since}"
            : $"{(last.Value > first.Value ? "Up" : "Down")} from {Text(first.Value)} on {since} to {Text(last.Value)}";
    }

    /// <summary>At most eight dates below a line, so that they can be read. The others are empty.</summary>
    public static string[] DayLabels(CardHistory history)
    {
        var step = (history.Days.Count + 7) / 8;
        return history.Days.Select((d, i) => i % step == 0 ? d.Day.ToString("d MMM", CultureInfo.InvariantCulture) : "").ToArray();
    }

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
    public static (string Text, bool Up)? Trend(CardDefinition card, ChartPoints points)
    {
        if (card.GroupBy?.Bucket != "month") return null;
        var count = points.Labels.Length;
        if (count < 2) return null;
        var (before, last) = (points.Values[count - 2], points.Values[count - 1]);
        if (before <= 0 || before == last) return null;
        var percent = Math.Round(Math.Abs(last - before) / before * 100);
        var up = last > before;
        return ($"{(up ? "▲ Up" : "▼ Down")} {percent:0}%: {points.Labels[count - 1]} against {points.Labels[count - 2]}", up);
    }

    /// <summary>The label the database gives the period that <paramref name="today"/> is in, as in each dialect's Bucket.</summary>
    public static string? PeriodOf(string? bucket, DateOnly today, int yearStartMonth)
    {
        string Text(DateOnly day, string format) => day.ToString(format, CultureInfo.InvariantCulture);
        var year = (today.Year * 12 + today.Month - yearStartMonth) / 12;
        return bucket switch
        {
            "day" => Text(today, "yyyy-MM-dd"),
            "week" => Text(today.AddDays(-(((int)today.DayOfWeek + 6) % 7)), "yyyy-MM-dd"),
            "month" => Text(today, "yyyy-MM"),
            "quarter" => $"{year}-Q{(today.Month + 12 - yearStartMonth) % 12 / 3 + 1}",
            "year" => $"{year}",
            _ => null,
        };
    }

    /// <summary>
    /// Chart points for one currency. Month charts get every month from the first filter date to today,
    /// so a month with no sales shows as zero instead of vanishing. The period that is not over is kept apart:
    /// drawn beside whole ones it looks like a crash.
    /// </summary>
    public static ChartPoints Points(CardDefinition card, CardResult result, string? currency, DateOnly today, int yearStartMonth = 1)
    {
        // Results saved before date charts stopped being split can hold a month more than once.
        var points = result.Series.Where(p => p.Currency == currency).GroupBy(p => p.Label)
            .Select(g => (Label: g.Key, Value: g.Sum(p => (double)p.Value))).ToList();
        var bucket = card.GroupBy?.Bucket;
        var running = PeriodOf(bucket, today, yearStartMonth);

        var from = card.Filters.FirstOrDefault(f => f.Field == card.GroupBy?.Field && f.Op == ">=")?.Value;
        if (bucket == "month" && from is { } value && DateToken.TryRead(value) is { } token)
        {
            var byMonth = points.ToDictionary(p => p.Label, p => p.Value);
            var first = token.Resolve(today, 1);
            points.Clear();
            for (var month = new DateOnly(first.Year, first.Month, 1); month <= today; month = month.AddMonths(1))
            {
                var label = month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                points.Add((label == running ? label : month.ToString("MMM", CultureInfo.InvariantCulture), byMonth.GetValueOrDefault(label)));
            }
        }

        var unfinished = running is null ? -1 : points.FindIndex(p => p.Label == running);
        string? soFar = null;
        if (unfinished >= 0)
        {
            // A watched card reads whole months only, so it knows nothing about this one.
            if (card.Watch is null)
            {
                var name = bucket switch
                {
                    "day" => "Today", "week" => "This week", "month" => today.ToString("MMMM", CultureInfo.InvariantCulture), _ => running,
                };
                var amount = (decimal)points[unfinished].Value;
                soFar = $"{name} so far: {(HasAmount(card) ? Money(currency, amount) : Number(amount))}";
            }
            points.RemoveAt(unfinished);
        }
        return new ChartPoints(points.Select(p => p.Label).ToArray(), points.Select(p => p.Value).ToArray(), soFar);
    }
}

/// <param name="SoFar">The period that is not over yet, in words. It is not among the points.</param>
public sealed record ChartPoints(string[] Labels, double[] Values, string? SoFar);
