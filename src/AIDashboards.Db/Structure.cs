using AIDashboards.Core;

namespace AIDashboards.Db;

/// <summary><see cref="Type"/> is the database's base type name. <see cref="Length"/> is in characters, -1 for unlimited.</summary>
public sealed record ColumnDetail(string Name, string Type, ColumnKind Kind, int Length = 0, bool IsKey = false);

/// <summary><see cref="Rows"/> comes from statistics and is null when unknown, as for views.</summary>
public sealed record TableDetail(string Name, string? Schema, string ObjectName, IReadOnlyList<ColumnDetail> Columns, long? Rows)
{
    /// <summary>The single key column, or null when the key is missing or has several columns.</summary>
    public ColumnDetail? Key => Columns.Count(c => c.IsKey) == 1 ? Columns.First(c => c.IsKey) : null;
}

public sealed record ForeignKey(string FromTable, string FromColumn, string ToTable, string ToColumn);

public sealed record DatabaseStructure(IReadOnlyList<TableDetail> Tables, IReadOnlyList<ForeignKey> ForeignKeys);

/// <summary>A provider that can also describe the database for analysis. Uses fixed catalog queries only.</summary>
public interface IAnalysisProvider : IDatabaseProvider
{
    Task<DatabaseStructure> ReadStructureAsync(CancellationToken cancel = default);
}
