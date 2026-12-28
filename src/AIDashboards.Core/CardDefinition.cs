using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIDashboards.Core;

public enum CardKind { Number, Table, Bar, Line }

/// <summary>Order matters: it is the urgency order on the dashboard.</summary>
public enum CardCategory { OverdueMoney, OverdueWork, WaitingWork, LowStock, GettingWorse, Insight }

public sealed record CardDefinition
{
    public int Version { get; init; } = 1;
    public CardKind Kind { get; init; }
    public CardCategory Category { get; init; }
    public string Title { get; init; } = "";
    /// <summary>What one row is, in plain words: "Invoices", "Orders".</summary>
    public string Noun { get; init; } = "Items";
    public string Source { get; init; } = "";
    public List<Lookup> Lookups { get; init; } = [];
    public List<Related> Related { get; init; } = [];
    public List<Computed> Computed { get; init; } = [];
    public List<Filter> Filters { get; init; } = [];
    public List<Measure> Measures { get; init; } = [];
    public GroupBy? GroupBy { get; init; }
    public string? Currency { get; init; }
    public string? AgeFrom { get; init; }
    public List<string> Detail { get; init; } = [];
    public int? Limit { get; init; }
    /// <summary>The measure that is money at risk, or null when the card has none.</summary>
    public string? Money { get; init; }
    /// <summary>Set on a card that shows only when a month is worse than the months before it.</summary>
    public Watch? Watch { get; init; }

    /// <summary>The measure to rank and show as money. An older money card is taken to mean its first total.</summary>
    public Measure? MoneyMeasure() => Money is not null
        ? Measures.FirstOrDefault(m => m.Name == Money)
        : Category == CardCategory.OverdueMoney ? Measures.FirstOrDefault(m => m.Fn is not ("count" or "countDistinct")) : null;

    /// <summary>The date a range applies to: what makes an item late, or what a chart runs over. Null when neither.</summary>
    public string? RangeDate() => Watch is null
        ? AgeFrom ?? (GroupBy is { Bucket: not null } group ? group.Field : null)
        : GroupBy?.Field;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static CardDefinition Parse(string json) =>
        JsonSerializer.Deserialize<CardDefinition>(json, Json) ?? throw new JsonException("Empty card definition.");

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

/// <summary>Many-to-one link. <see cref="On"/> is [column on source, unique column on target].</summary>
public sealed record Lookup(string Name, string Table, string[] On);

/// <summary>One-to-many total, summed per parent row before use. <see cref="On"/> is [unique column on source, column on child].</summary>
public sealed record Related
{
    public string Name { get; init; } = "";
    public string Table { get; init; } = "";
    public string[] On { get; init; } = [];
    public string Sum { get; init; } = "";
    public List<Filter> Filters { get; init; } = [];
}

/// <summary>Tokens alternate operand and operator, for example ["Total", "-", "paid"].</summary>
public sealed record Computed(string Name, string[] Expr);

public sealed record Filter
{
    public string? Field { get; init; }
    public string? Op { get; init; }
    public JsonElement? Value { get; init; }
    /// <summary>At least one of these must be true.</summary>
    public List<Filter>? Any { get; init; }
}

public sealed record Measure(string Name, string Fn, string? Of = null);

/// <summary>
/// Compares the last whole month with the average of the three before it. <see cref="Bad"/> is the direction
/// that is bad news, "up" or "down". With <see cref="Per"/> the value is the first measure divided by that one,
/// such as returns as a share of sales.
/// </summary>
public sealed record Watch(string Bad, int Percent, string? Per = null);

/// <summary><see cref="Key"/> keeps two customers with the same name apart.</summary>
public sealed record GroupBy(string Field, string? Bucket = null, string? Key = null);

public static class FilterOps
{
    public static readonly IReadOnlySet<string> All =
        new HashSet<string> { "=", "!=", "<", "<=", ">", ">=", "in", "notIn", "isNull", "notNull" };
}

/// <summary>A filter value that means a date relative to today.</summary>
public sealed record DateToken(string Date, int OffsetDays = 0, int OffsetMonths = 0)
{
    public static DateToken? TryRead(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("date", out _)) return null;
        return value.Deserialize<DateToken>(CardDefinition.Json);
    }

    public DateOnly Resolve(DateOnly today, int financialYearStartMonth)
    {
        var start = Date switch
        {
            "today" => today,
            "startOfMonth" => new DateOnly(today.Year, today.Month, 1),
            "startOfFinancialYear" => new DateOnly(
                today.Month >= financialYearStartMonth ? today.Year : today.Year - 1, financialYearStartMonth, 1),
            _ => throw new InvalidOperationException($"Unknown date token '{Date}'."),
        };
        return start.AddMonths(OffsetMonths).AddDays(OffsetDays);
    }
}
