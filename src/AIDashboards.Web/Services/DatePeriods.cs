namespace AIDashboards.Web.Services;

/// <summary>The choices of the date filter.</summary>
public static class DatePeriods
{
    public const string Today = "today", Custom = "custom";

    public static readonly (string Value, string Text)[] All =
        [(Today, "Today"), ("week", "This week"), ("month", "This month"), ("year", "Year to date"), (Custom, "Choose dates")];

    /// <summary>
    /// Null for "Today": that is everything outstanding as of today. Cutting it to items dated today
    /// would hide every overdue one.
    /// </summary>
    public static CardDates? Range(string period, DateOnly today, DateOnly? from = null, DateOnly? to = null) => period switch
    {
        "week" => new CardDates(today.AddDays(-(((int)today.DayOfWeek + 6) % 7)), today),
        "month" => new CardDates(new DateOnly(today.Year, today.Month, 1), today),
        "year" => new CardDates(new DateOnly(today.Year, 1, 1), today),
        Custom when from is not null || to is not null => new CardDates(from, to),
        _ => null,
    };

    public static string Describe(CardDates range) =>
        (range.From is { } from ? $"from {from:d MMM yyyy} " : "") + (range.To is { } to ? $"up to {to:d MMM yyyy}" : "onwards");
}
