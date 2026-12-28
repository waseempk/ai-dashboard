namespace AIDashboards.Db;

/// <summary>The two small queries analysis runs against user data. They pass the same guard as cards.</summary>
public sealed class SampleCompiler(ISqlDialect dialect)
{
    public const int SampleRows = 1000;

    /// <summary>Some recent rows of chosen columns. "Recent" means the highest key, which an index serves.</summary>
    public CompiledQuery Rows(TableDetail table, IReadOnlyList<string> columns, int rows = SampleRows)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        string Name(string identifier)
        {
            names.Add(identifier);
            return dialect.Quote(identifier);
        }

        var select = string.Join(", ", columns.Select((c, i) => $"{Name("s")}.{Name(c)} AS {Name($"c{i}")}"));
        // Without a single key, sorting could mean reading a whole large table, so any rows are taken.
        var order = table.Key is { } key ? $" ORDER BY {Name("s")}.{Name(key.Name)} DESC" : "";
        return Finish(select, $"{Source(table, Name)} AS {Name("s")}{order}", rows, names, table);
    }

    /// <summary>Of the recent values in one column, how many exist in another table's key, and how many different ones there are.</summary>
    public CompiledQuery LinkTest(TableDetail from, string column, TableDetail to, string key)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        string Name(string identifier)
        {
            names.Add(identifier);
            return dialect.Quote(identifier);
        }

        var source = $"{Name("s")}.{Name(column)}";
        var order = from.Key is { } fromKey ? $" ORDER BY {Name("s")}.{Name(fromKey.Name)} DESC" : "";
        var inner = Select($"{source} AS {Name("v")}",
            $"{Source(from, Name)} AS {Name("s")} WHERE {source} IS NOT NULL{order}", SampleRows);
        var target = $"{Name("t")}.{Name(key)}";

        return Finish($"COUNT(*) AS {Name("n")}, COUNT({target}) AS {Name("m")}, COUNT(DISTINCT {Name("b")}.{Name("v")}) AS {Name("d")}",
            $"({inner}) AS {Name("b")} LEFT JOIN {Source(to, Name)} AS {Name("t")} ON {target} = {Name("b")}.{Name("v")}",
            1, names, from, to);
    }

    private static string Source(TableDetail table, Func<string, string> name) =>
        table.Schema is null ? name(table.ObjectName) : $"{name(table.Schema)}.{name(table.ObjectName)}";

    private string Select(string select, string from, int rows)
    {
        var top = dialect.LimitPrefix(rows);
        var end = dialect.LimitSuffix(rows);
        return $"SELECT {(top.Length == 0 ? "" : top + " ")}{select} FROM {from}{(end.Length == 0 ? "" : " " + end)}";
    }

    private CompiledQuery Finish(string select, string from, int rows, HashSet<string> names, params TableDetail[] tables) =>
        new(new SqlQuery(Select(select, from, rows), new Dictionary<string, object>()),
            tables.Select(t => (t.Schema, t.ObjectName)).ToHashSet(), names);
}
