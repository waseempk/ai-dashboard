namespace AIDashboards.Core;

public enum ColumnKind { Number, Text, Date, Bool, Other }

public sealed record ColumnInfo(string Name, ColumnKind Kind, bool IsUnique = false);

/// <summary>
/// <see cref="Name"/> is what a card definition uses. Databases with schemas also give
/// <see cref="Schema"/> and <see cref="ObjectName"/>, so the two parts are quoted separately.
/// </summary>
public sealed record TableInfo(string Name, IReadOnlyList<ColumnInfo> Columns, string? Schema = null, string? ObjectName = null)
{
    public ColumnInfo? Column(string name) =>
        Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
}

public sealed record SchemaCatalog(IReadOnlyList<TableInfo> Tables)
{
    public TableInfo? Table(string name) =>
        Tables.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
}

public sealed record QueryContext(DateOnly Today, int FinancialYearStartMonth = 1)
{
    /// <summary>The dates the owner is looking at. Applied to a card's own date, on top of its rule.</summary>
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
}
