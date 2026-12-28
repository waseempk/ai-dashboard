using System.Globalization;
using System.Text.Json;
using AIDashboards.Core;

namespace AIDashboards.Db;

public sealed record CompiledQuery(SqlQuery Query, IReadOnlySet<(string? Schema, string Name)> Tables, IReadOnlySet<string> Identifiers);

/// <summary>
/// Turns a validated definition into SQL. Shape:
/// SELECT ... FROM (SELECT columns FROM source joins WHERE plain filters) AS b WHERE calculated filters.
/// Summary, series and detail queries share the inner query, so a number and its rows always agree.
/// </summary>
public sealed class CardCompiler(ISqlDialect dialect, SchemaCatalog catalog)
{
    public const int DetailRowLimit = 1000;
    public const int GroupLimit = 1000;

    public CompiledQuery Summary(CardDefinition card, QueryContext context)
    {
        var build = new Build(dialect, catalog, card, context);
        var select = new List<string>();
        var currency = card.Currency is null ? null : build.Field(card.Currency);
        if (currency is not null) select.Add($"{build.Outer(currency)} AS {build.Name("__currency")}");
        select.Add($"COUNT(*) AS {build.Name("__count")}");
        foreach (var measure in card.Measures) select.Add($"{build.Aggregate(measure)} AS {build.Name(measure.Name)}");
        if (card.AgeFrom is not null)
            select.Add($"MIN({build.Outer(build.Field(card.AgeFrom))}) AS {build.Name("__oldest")}");

        var tail = currency is null ? "" : $" GROUP BY {build.Outer(currency)} ORDER BY {build.Outer(currency)}";
        return build.Finish(select, tail, GroupLimit);
    }

    /// <param name="currencyValue">Restricts to one currency, used so that "top N" is top N per currency.</param>
    public CompiledQuery Series(CardDefinition card, QueryContext context, (bool Apply, string? Value) currencyValue = default,
        Measure? measure = null)
    {
        var group = card.GroupBy ?? throw new InvalidOperationException("The card has nothing to group by.");
        var build = new Build(dialect, catalog, card, context);
        var select = new List<string>();
        var groups = new List<string>();

        var currency = card.Currency is null ? null : build.Field(card.Currency);
        if (currency is not null)
        {
            select.Add($"{build.Outer(currency)} AS {build.Name("__currency")}");
            groups.Add(build.Outer(currency));
            if (currencyValue.Apply) build.RestrictOuter(currency, currencyValue.Value);
        }

        var field = build.Outer(build.Field(group.Field));
        var label = group.Bucket is null ? field : dialect.Bucket(field, group.Bucket, context.FinancialYearStartMonth);
        select.Add($"{label} AS {build.Name("__label")}");
        select.Add($"{build.Aggregate(measure ?? card.Measures[0])} AS {build.Name("__value")}");
        groups.Add(label);
        // A date chart has one point per period; splitting it by a second field would repeat periods.
        if (group.Key is not null && group.Bucket is null) groups.Add(build.Outer(build.Field(group.Key)));

        var order = card.Kind == CardKind.Bar ? $"{build.Name("__value")} DESC, {build.Name("__label")}" : build.Name("__label");
        // Servers may return equal labels in any order, so the currency settles it.
        if (currency is not null) order += $", {build.Name("__currency")}";
        return build.Finish(select, $" GROUP BY {string.Join(", ", groups)} ORDER BY {order}", card.Limit ?? GroupLimit);
    }

    public CompiledQuery Detail(CardDefinition card, QueryContext context)
    {
        var build = new Build(dialect, catalog, card, context);
        var select = card.Detail.Select(name => $"{build.Outer(build.Field(name))} AS {build.Name(name)}").ToList();
        var order = card.AgeFrom is not null ? build.Outer(build.Field(card.AgeFrom))
            : build.Outer(build.Field(card.Detail[0]));
        // One row more than the limit shows whether the list was cut.
        return build.Finish(select, $" ORDER BY {order}", DetailRowLimit + 1);
    }

    private sealed class Build(ISqlDialect dialect, SchemaCatalog catalog, CardDefinition card, QueryContext context)
    {
        private readonly Dictionary<string, object> _parameters = [];
        private readonly HashSet<string> _identifiers = new(StringComparer.Ordinal);
        private readonly HashSet<(string?, string)> _tables = [];
        private readonly List<string> _projection = [];
        private readonly Dictionary<string, string> _aliases = [];
        private readonly List<string> _outerExtra = [];

        public string Name(string identifier)
        {
            _identifiers.Add(identifier);
            return dialect.Quote(identifier);
        }

        private string Table(string name)
        {
            var table = catalog.Table(name) ?? throw new InvalidOperationException("The card was not validated.");
            var objectName = table.ObjectName ?? table.Name;
            _tables.Add((table.Schema, objectName));
            return table.Schema is null ? Name(objectName) : $"{Name(table.Schema)}.{Name(objectName)}";
        }

        private string Column(string alias, string column) => $"{Name(alias)}.{Name(column)}";

        /// <summary>Expression for a field inside the inner query.</summary>
        private string Inner(string field)
        {
            if (card.Computed.FirstOrDefault(c => c.Name == field) is { } computed)
                return dialect.Amount(string.Join(" ", computed.Expr.Select((token, i) =>
                    i % 2 == 1 ? token
                    : decimal.TryParse(token, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? Parameter(number)
                    : Inner(token))));
            if (card.Related.Any(r => r.Name == field)) return $"COALESCE({Column(field, "total")}, 0)";
            var dot = field.IndexOf('.');
            return dot < 0 ? Column("s", field) : Column(field[..dot], field[(dot + 1)..]);
        }

        /// <summary>Projects a field out of the inner query and returns its alias.</summary>
        public string Field(string field)
        {
            if (_aliases.TryGetValue(field, out var alias)) return alias;
            alias = $"f{_aliases.Count}";
            _aliases[field] = alias;
            _projection.Add($"{Inner(field)} AS {Name(alias)}");
            return alias;
        }

        public string Outer(string alias) => Column("b", alias);

        public string Aggregate(Measure measure)
        {
            if (measure.Fn == "count") return "COUNT(*)";
            var value = Outer(Field(measure.Of!));
            return measure.Fn switch
            {
                "countDistinct" => $"COUNT(DISTINCT {value})",
                "sum" => dialect.Amount($"COALESCE(SUM({dialect.Summable(value)}), 0)"),
                "avg" => dialect.Amount(dialect.Average(value)),
                "min" => $"MIN({value})",
                "max" => $"MAX({value})",
                _ => throw new InvalidOperationException($"Unknown function '{measure.Fn}'."),
            };
        }

        public void RestrictOuter(string alias, string? value) =>
            _outerExtra.Add(value is null ? $"{Outer(alias)} IS NULL" : $"{Outer(alias)} = {Parameter(value)}");

        public CompiledQuery Finish(List<string> select, string tail, int limit)
        {
            var computedNames = card.Computed.Select(c => c.Name).ToHashSet();
            var outer = card.Filters.Where(f => f.Field is not null && computedNames.Contains(f.Field))
                .Select(f => Condition(f, Outer(Field(f.Field!)), name => Outer(Field(name))))
                .ToList();
            outer.AddRange(_outerExtra);

            var joins = new List<string>();
            foreach (var lookup in card.Lookups)
                joins.Add($"LEFT JOIN {Table(lookup.Table)} AS {Name(lookup.Name)} ON " +
                          $"{Column(lookup.Name, lookup.On[1])} = {Inner(lookup.On[0])}");
            foreach (var related in card.Related)
            {
                var key = Name(related.On[1]);
                var where = related.Filters.Select(f => Condition(f, Name(f.Field!), Name)).ToList();
                var filter = where.Count == 0 ? "" : $" WHERE {string.Join(" AND ", where)}";
                joins.Add($"LEFT JOIN (SELECT {key}, SUM({dialect.Summable(Name(related.Sum))}) AS {Name("total")} FROM {Table(related.Table)}{filter} " +
                          $"GROUP BY {key}) AS {Name(related.Name)} ON {Column(related.Name, related.On[1])} = {Column("s", related.On[0])}");
            }

            var inner = card.Filters.Where(f => f.Field is null || !computedNames.Contains(f.Field))
                .Select(f => Condition(f, f.Field is null ? "" : Inner(f.Field), Inner))
                .ToList();
            if (card.RangeDate() is { } dated)
            {
                if (context.From is { } from) inner.Add(DateCondition(Inner(dated), ">=", from));
                if (context.To is { } to) inner.Add(DateCondition(Inner(dated), "<=", to));
            }

            var source = $"{Table(card.Source)} AS {Name("s")}";
            var projection = _projection.Count == 0 ? $"1 AS {Name("f0")}" : string.Join(", ", _projection);
            var top = dialect.LimitPrefix(limit);
            var sql = $"SELECT {(top.Length == 0 ? "" : top + " ")}{string.Join(", ", select)} FROM (SELECT {projection} FROM {source}" +
                      (joins.Count == 0 ? "" : " " + string.Join(" ", joins)) +
                      (inner.Count == 0 ? "" : $" WHERE {string.Join(" AND ", inner)}") +
                      $") AS {Name("b")}" +
                      (outer.Count == 0 ? "" : $" WHERE {string.Join(" AND ", outer)}") +
                      tail + (dialect.LimitSuffix(limit) is { Length: > 0 } end ? " " + end : "");
            return new CompiledQuery(new SqlQuery(sql, _parameters), _tables, _identifiers);
        }

        private string Parameter(object value)
        {
            var name = dialect.Parameter(_parameters.Count);
            _parameters[name] = value;
            return name;
        }

        private string Value(JsonElement value) => Parameter(value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Number => value.TryGetInt64(out var whole) ? whole : value.GetDecimal(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidOperationException("Unsupported value."),
        });

        private string Condition(Filter filter, string left, Func<string, string> resolve)
        {
            if (filter.Any is not null)
                return "(" + string.Join(" OR ", filter.Any.Select(f => Condition(f, resolve(f.Field!), resolve))) + ")";

            switch (filter.Op)
            {
                case "isNull": return $"{left} IS NULL";
                case "notNull": return $"{left} IS NOT NULL";
            }

            var value = filter.Value!.Value;
            // "Not marked" includes empty, otherwise rows silently disappear.
            if (value.ValueKind == JsonValueKind.False && filter.Op == "=")
                return $"({left} IS NULL OR {left} = {Value(value)})";
            if (value.ValueKind == JsonValueKind.True && filter.Op == "!=")
                return $"({left} IS NULL OR {left} != {Value(value)})";

            if (filter.Op is "in" or "notIn")
            {
                var list = string.Join(", ", value.EnumerateArray().Select(Value).ToList());
                return filter.Op == "in" ? $"{left} IN ({list})" : $"({left} IS NULL OR {left} NOT IN ({list}))";
            }
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("field", out var other))
                return $"{left} {filter.Op} {resolve(other.GetString()!)}";
            if (DateToken.TryRead(value) is { } token)
                return DateCondition(left, filter.Op!, token.Resolve(context.Today, context.FinancialYearStartMonth));

            return filter.Op == "!=" ? $"({left} IS NULL OR {left} != {Value(value)})" : $"{left} {filter.Op} {Value(value)}";
        }

        // Columns may hold a time of day, so whole days are compared as ranges.
        private string DateCondition(string left, string op, DateOnly date)
        {
            string Day(DateOnly d) => Parameter(d);
            return op switch
            {
                "<" or ">=" => $"{left} {op} {Day(date)}",
                "<=" => $"{left} < {Day(date.AddDays(1))}",
                ">" => $"{left} >= {Day(date.AddDays(1))}",
                "=" => $"({left} >= {Day(date)} AND {left} < {Day(date.AddDays(1))})",
                "!=" => $"({left} IS NULL OR {left} < {Day(date)} OR {left} >= {Day(date.AddDays(1))})",
                _ => throw new InvalidOperationException($"'{op}' cannot be used with a date."),
            };
        }
    }
}
