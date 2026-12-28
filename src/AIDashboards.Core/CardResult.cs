namespace AIDashboards.Core;

/// <summary>One currency's totals. <see cref="Currency"/> is null when the card has no currency.</summary>
public sealed record SummaryRow(string? Currency, long Count, Dictionary<string, decimal?> Measures);

public sealed record SeriesPoint(string? Currency, string Label, decimal Value);

/// <summary>Totals and chart points only. Detail rows are never stored.</summary>
/// <summary>One currency's last month against its usual level. A rate is a fraction, so 0.05 is 5%.</summary>
public sealed record Change(string? Currency, string Month, decimal Now, decimal Usual, bool Worse);

public sealed record CardResult(
    long ItemCount,
    DateOnly? OldestItem,
    List<SummaryRow> Summary,
    List<SeriesPoint> Series,
    DateOnly? NewestData = null,
    List<Change>? Changes = null)
{
    /// <summary>A watched number needs attention only when it got worse; anything else when something matches.</summary>
    public bool NeedsAttention() => Changes is null ? ItemCount > 0 : Changes.Any(c => c.Worse);
}

public sealed record DetailRows(List<string> Columns, List<object?[]> Rows, bool Truncated);
