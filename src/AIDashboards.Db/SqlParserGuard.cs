using System.Collections;
using SqlParser;
using SqlParser.Ast;
using SqlParser.Dialects;
using SqlParser.Tokens;

namespace AIDashboards.Db;

/// <summary>Guard rules for dialects parsed with SqlParserCS. Used by SQLite, MySQL and MariaDB.</summary>
public static class SqlParserGuard
{
    public static readonly IReadOnlySet<string> SqliteFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "COUNT", "SUM", "AVG", "MIN", "MAX", "COALESCE", "ROUND", "strftime", "date" };

    // Node type -> the only properties that may hold a value.
    private static readonly Dictionary<Type, string[]> Allowed = new()
    {
        [typeof(Statement.Select)] = ["Query"],
        [typeof(Query)] = ["Body", "OrderBy", "Limit"],
        [typeof(SetExpression.SelectExpression)] = ["Select"],
        [typeof(Select)] = ["Projection", "From", "Selection", "GroupBy"],
        [typeof(SelectItem.ExpressionWithAlias)] = ["Expression", "Alias"],
        [typeof(SelectItem.UnnamedExpression)] = ["Expression"],
        [typeof(TableWithJoins)] = ["Relation", "Joins"],
        [typeof(TableFactor.Table)] = ["Name", "Alias"],
        [typeof(TableFactor.Derived)] = ["SubQuery", "Alias"],
        [typeof(TableAlias)] = ["Name"],
        [typeof(Join)] = ["Relation", "JoinOperator"],
        [typeof(JoinOperator.LeftOuter)] = ["JoinConstraint"],
        [typeof(JoinConstraint.On)] = ["Expression"],
        [typeof(GroupByExpression.Expressions)] = ["ColumnNames"],
        [typeof(OrderBy)] = ["Expressions"],
        [typeof(OrderByExpression)] = ["Expression", "Asc"],
        [typeof(Expression.BinaryOp)] = ["Left", "Op", "Right"],
        [typeof(Expression.Nested)] = ["Expression"],
        [typeof(Expression.IsNull)] = ["Expression"],
        [typeof(Expression.IsNotNull)] = ["Expression"],
        [typeof(Expression.InList)] = ["Expression", "List", "Negated"],
        [typeof(Expression.Identifier)] = ["Ident"],
        [typeof(Expression.CompoundIdentifier)] = ["Idents"],
        [typeof(Expression.LiteralValue)] = ["Value"],
        [typeof(Expression.Function)] = ["Name", "Args"],
        [typeof(FunctionArguments.List)] = ["ArgumentList"],
        [typeof(FunctionArgumentList)] = ["Args", "DuplicateTreatment"],
        [typeof(FunctionArg.Unnamed)] = ["FunctionArgExpression"],
        [typeof(FunctionArgExpression.FunctionExpression)] = ["Expression"],
        [typeof(FunctionArgExpression.Wildcard)] = [],
        [typeof(Value.Number)] = ["Value", "Long"],
        [typeof(Value.SingleQuotedString)] = ["Value"],
        [typeof(Value.Placeholder)] = ["Value"],
        [typeof(Ident)] = ["Value", "QuoteStyle"],
        [typeof(ObjectName)] = ["Values"],
    };

    public static void Check(CompiledQuery compiled, Dialect dialect, IReadOnlySet<string>? functions = null)
    {
        functions ??= SqliteFunctions;
        var sql = compiled.Query.Text;

        Sequence<Statement> statements;
        try
        {
            // Comments are refused outright: some engines run certain comment forms as code.
            foreach (var token in new Tokenizer().Tokenize(sql, dialect))
                if (token is Whitespace space && space.ToString().TrimStart() is var text &&
                    (text.StartsWith("--", StringComparison.Ordinal) || text.StartsWith("/*", StringComparison.Ordinal) ||
                     text.StartsWith('#')))
                    throw new QueryRejectedException("comments are not allowed.");

            statements = new SqlQueryParser().Parse(sql, dialect);
        }
        catch (Exception error) when (error is not QueryRejectedException)
        {
            throw new QueryRejectedException("it could not be parsed.");
        }

        if (statements.Count != 1) throw new QueryRejectedException("exactly one statement is allowed.");
        if (statements[0] is not Statement.Select select) throw new QueryRejectedException("only SELECT is allowed.");
        if (select.Query.Limit is not Expression.LiteralValue { Value: Value.Number limit } ||
            !int.TryParse(limit.Value, out var rows) || rows is < 1 or > QueryGuard.MaxRowLimit)
            throw new QueryRejectedException("a row limit is required.");

        Walk(select, compiled, functions);
    }

    private static void Walk(object node, CompiledQuery compiled, IReadOnlySet<string> functions)
    {
        var type = node.GetType();
        if (!Allowed.TryGetValue(type, out var allowed))
            throw new QueryRejectedException($"'{type.Name}' is not allowed.");

        switch (node)
        {
            case Expression.Function function:
                var name = string.Join(".", function.Name.Values.Select(v => v.Value));
                if (function.Name.Values.Count != 1 || !functions.Contains(name))
                    throw new QueryRejectedException($"the function '{name}' is not allowed.");
                break;
            case TableFactor.Table table:
                if (table.Name.Values.Count != 1 || !compiled.Tables.Contains((null, table.Name.Values[0].Value)))
                    throw new QueryRejectedException($"the table '{table.Name}' is not part of this card.");
                break;
            case Ident ident:
                // Some dialects read a placeholder such as @p0 as a name.
                if (!compiled.Identifiers.Contains(ident.Value) && !functions.Contains(ident.Value) &&
                    !(ident.QuoteStyle is null && compiled.Query.Parameters.ContainsKey(ident.Value)))
                    throw new QueryRejectedException($"'{ident.Value}' is not part of this card.");
                break;
        }

        foreach (var property in type.GetProperties())
        {
            if (property.GetIndexParameters().Length > 0 || property.Name == "EqualityContract") continue;
            var value = property.GetValue(node);
            if (value is null or false) continue;
            if (value is ICollection { Count: 0 }) continue;
            if (value is IEnumerable and not string && !((IEnumerable)value).Cast<object>().Any()) continue;
            if (!allowed.Contains(property.Name))
                throw new QueryRejectedException($"'{type.Name}.{property.Name}' is not allowed.");

            if (value is string || value.GetType().IsValueType) continue;
            if (value is IEnumerable items)
                foreach (var item in items) Walk(item, compiled, functions);
            else
                Walk(value, compiled, functions);
        }
    }
}
