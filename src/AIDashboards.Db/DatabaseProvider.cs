using AIDashboards.Core;

namespace AIDashboards.Db;

public sealed record SqlQuery(string Text, IReadOnlyDictionary<string, object> Parameters);

/// <summary>A query that passed <see cref="QueryGuard"/>. Only the guard can create one.</summary>
public sealed class GuardedQuery
{
    internal GuardedQuery(SqlQuery query) => Query = query;
    public SqlQuery Query { get; }
}

public sealed record RawRows(List<string> Columns, List<object?[]> Rows);

/// <summary>There is deliberately no way to run a text statement: execution takes a <see cref="GuardedQuery"/>.</summary>
public interface IDatabaseProvider
{
    ISqlDialect Dialect { get; }
    Task<SchemaCatalog> ReadCatalogAsync(CancellationToken cancel = default);
    Task<RawRows> ExecuteAsync(GuardedQuery query, TimeSpan timeout, CancellationToken cancel = default);
}
