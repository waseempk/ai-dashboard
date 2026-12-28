using System.Collections;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AIDashboards.Db.SqlServer;

/// <summary>
/// Guard rules for T-SQL, parsed with Microsoft's own parser. A node type that is not listed, or a filled
/// property that is not listed for its type, rejects the statement. So hints, INTO, PERCENT and the like
/// are refused without being named.
/// </summary>
public static class ScriptDomGuard
{
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
        { "COUNT", "SUM", "AVG", "MIN", "MAX", "ROUND", "YEAR", "MONTH", "CONCAT", "DATEADD", "DATEDIFF" };

    private static readonly HashSet<string> TypeNames = new(StringComparer.OrdinalIgnoreCase) { "decimal", "varchar" };

    private static readonly Dictionary<Type, string[]> Allowed = new()
    {
        [typeof(TSqlScript)] = ["Batches"],
        [typeof(TSqlBatch)] = ["Statements"],
        [typeof(SelectStatement)] = ["QueryExpression"],
        [typeof(QuerySpecification)] = ["TopRowFilter", "SelectElements", "FromClause", "WhereClause", "GroupByClause", "OrderByClause"],
        [typeof(TopRowFilter)] = ["Expression"],
        [typeof(SelectScalarExpression)] = ["Expression", "ColumnName"],
        [typeof(IdentifierOrValueExpression)] = ["Value", "Identifier"],
        [typeof(FromClause)] = ["TableReferences"],
        [typeof(NamedTableReference)] = ["SchemaObject", "Alias"],
        [typeof(QueryDerivedTable)] = ["QueryExpression", "Alias"],
        [typeof(QualifiedJoin)] = ["FirstTableReference", "SecondTableReference", "SearchCondition", "QualifiedJoinType"],
        [typeof(SchemaObjectName)] = ["Identifiers", "Count", "BaseIdentifier", "SchemaIdentifier"],
        [typeof(MultiPartIdentifier)] = ["Identifiers", "Count"],
        [typeof(Identifier)] = ["Value", "QuoteType"],
        [typeof(WhereClause)] = ["SearchCondition"],
        [typeof(GroupByClause)] = ["GroupingSpecifications"],
        [typeof(ExpressionGroupingSpecification)] = ["Expression"],
        [typeof(OrderByClause)] = ["OrderByElements"],
        [typeof(ExpressionWithSortOrder)] = ["Expression", "SortOrder"],
        [typeof(ColumnReferenceExpression)] = ["MultiPartIdentifier", "ColumnType"],
        [typeof(VariableReference)] = ["Name"],
        [typeof(IntegerLiteral)] = ["Value", "LiteralType"],
        [typeof(StringLiteral)] = ["Value", "LiteralType"],
        [typeof(IdentifierLiteral)] = ["Value", "LiteralType"],
        [typeof(BinaryExpression)] = ["BinaryExpressionType", "FirstExpression", "SecondExpression"],
        [typeof(ParenthesisExpression)] = ["Expression"],
        [typeof(FunctionCall)] = ["FunctionName", "Parameters", "UniqueRowFilter"],
        [typeof(CoalesceExpression)] = ["Expressions"],
        [typeof(CastCall)] = ["DataType", "Parameter"],
        [typeof(ConvertCall)] = ["DataType", "Parameter", "Style"],
        [typeof(SqlDataTypeReference)] = ["SqlDataTypeOption", "Name", "Parameters"],
        [typeof(BooleanBinaryExpression)] = ["BinaryExpressionType", "FirstExpression", "SecondExpression"],
        [typeof(BooleanComparisonExpression)] = ["ComparisonType", "FirstExpression", "SecondExpression"],
        [typeof(BooleanIsNullExpression)] = ["Expression", "IsNot"],
        [typeof(BooleanParenthesisExpression)] = ["Expression"],
        [typeof(InPredicate)] = ["Expression", "Values", "NotDefined"],
    };

    public static void Check(CompiledQuery compiled)
    {
        using var reader = new StringReader(compiled.Query.Text);
        var tree = new TSql170Parser(initialQuotedIdentifiers: true).Parse(reader, out var errors);
        if (errors.Count > 0 || tree is not TSqlScript script) throw new QueryRejectedException("it could not be parsed.");

        if (script.ScriptTokenStream.Any(t => t.TokenType is TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
            throw new QueryRejectedException("comments are not allowed.");

        if (script.Batches.Count != 1 || script.Batches[0].Statements.Count != 1)
            throw new QueryRejectedException("exactly one statement is allowed.");
        if (script.Batches[0].Statements[0] is not SelectStatement { QueryExpression: QuerySpecification query })
            throw new QueryRejectedException("only SELECT is allowed.");

        var top = query.TopRowFilter?.Expression;
        while (top is ParenthesisExpression inner) top = inner.Expression;
        if (top is not IntegerLiteral limit || !int.TryParse(limit.Value, out var rows) || rows is < 1 or > QueryGuard.MaxRowLimit)
            throw new QueryRejectedException("a row limit is required.");

        Walk(script, compiled);
    }

    private static void Walk(TSqlFragment node, CompiledQuery compiled)
    {
        var type = node.GetType();
        if (!Allowed.TryGetValue(type, out var allowed))
            throw new QueryRejectedException($"'{type.Name}' is not allowed.");

        switch (node)
        {
            case FunctionCall function when !Functions.Contains(function.FunctionName.Value):
                throw new QueryRejectedException($"the function '{function.FunctionName.Value}' is not allowed.");
            // A wildcard is only for COUNT(*).
            case FunctionCall function when !function.FunctionName.Value.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                    && function.Parameters.Any(IsWildcard):
                throw new QueryRejectedException("'*' is not allowed here.");
            case SelectScalarExpression select when IsWildcard(select.Expression):
                throw new QueryRejectedException("'*' is not allowed here.");
            case NamedTableReference table:
                var name = table.SchemaObject;
                if (name.Count != 2 || !compiled.Tables.Contains((name.SchemaIdentifier.Value, name.BaseIdentifier.Value)))
                    throw new QueryRejectedException("a table is not part of this card.");
                break;
            case IdentifierLiteral literal when !literal.Value.Equals("day", StringComparison.OrdinalIgnoreCase):
                throw new QueryRejectedException($"'{literal.Value}' is not allowed.");
            case Identifier identifier when !compiled.Identifiers.Contains(identifier.Value)
                    && !Functions.Contains(identifier.Value) && !TypeNames.Contains(identifier.Value)
                    && !identifier.Value.Equals("day", StringComparison.OrdinalIgnoreCase):
                throw new QueryRejectedException($"'{identifier.Value}' is not part of this card.");
        }

        foreach (var property in type.GetProperties())
        {
            // Position and token bookkeeping, shared by every node.
            if (property.DeclaringType == typeof(TSqlFragment) || property.GetIndexParameters().Length > 0) continue;
            var value = property.GetValue(node);
            if (value is null or false or 0) continue;
            if (value is Enum option && Convert.ToInt64(option) == 0) continue;
            if (value is ICollection { Count: 0 }) continue;
            if (!allowed.Contains(property.Name))
                throw new QueryRejectedException($"'{type.Name}.{property.Name}' is not allowed.");

            if (value is TSqlFragment child) Walk(child, compiled);
            else if (value is IEnumerable items and not string)
                foreach (var item in items.OfType<TSqlFragment>()) Walk(item, compiled);
        }
    }

    private static bool IsWildcard(ScalarExpression expression) =>
        expression is ColumnReferenceExpression { ColumnType: ColumnType.Wildcard };
}
