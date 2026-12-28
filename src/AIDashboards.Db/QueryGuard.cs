namespace AIDashboards.Db;

public sealed class QueryRejectedException(string reason) : Exception($"The query was rejected: {reason}");

/// <summary>
/// The only way to obtain a <see cref="GuardedQuery"/>. Each dialect checks the statement with a real
/// parser and an allow list: any node type, or any filled property on a node, that is not listed rejects it.
/// </summary>
public static class QueryGuard
{
    public const int MaxRowLimit = 1001;

    public static GuardedQuery Check(CompiledQuery compiled, ISqlDialect dialect)
    {
        dialect.Verify(compiled);
        return new GuardedQuery(compiled.Query);
    }
}
