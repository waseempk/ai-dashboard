using System.Collections;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using PgSqlParser;

namespace AIDashboards.Db.Postgres;

/// <summary>
/// Guard rules for PostgreSQL, parsed with PostgreSQL's own parser. A node type that is not listed, or a filled
/// field that is not listed for its type, rejects the statement.
/// </summary>
public static class PostgresGuard
{
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
        { "count", "sum", "avg", "min", "max", "round", "to_char", "date_trunc", "extract", "concat" };

    private static readonly HashSet<string> Types = ["numeric", "int4", "text"];

    private static readonly HashSet<string> Operators = ["=", "<>", "<", ">", "<=", ">=", "+", "-", "*", "/", "%"];

    // Protobuf message -> the only fields that may hold a value. "location" is only a position in the text.
    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        ["SelectStmt"] = ["target_list", "from_clause", "where_clause", "group_clause", "sort_clause", "limit_count", "limit_option", "op"],
        ["ResTarget"] = ["name", "val"],
        ["ColumnRef"] = ["fields"],
        ["String"] = ["sval"],
        ["RangeVar"] = ["schemaname", "relname", "inh", "relpersistence", "alias"],
        ["Alias"] = ["aliasname"],
        ["RangeSubselect"] = ["subquery", "alias"],
        ["JoinExpr"] = ["jointype", "larg", "rarg", "quals"],
        ["BoolExpr"] = ["boolop", "args"],
        ["A_Expr"] = ["kind", "name", "lexpr", "rexpr", "rexpr_list_start", "rexpr_list_end"],
        ["List"] = ["items"],
        ["NullTest"] = ["arg", "nulltesttype"],
        ["ParamRef"] = ["number"],
        ["A_Const"] = ["ival", "sval"],
        ["Integer"] = ["ival"],
        ["FuncCall"] = ["funcname", "args", "agg_star", "agg_distinct", "funcformat"],
        ["TypeCast"] = ["arg", "type_name"],
        ["TypeName"] = ["names", "typemod"],
        ["CoalesceExpr"] = ["args"],
        ["SortBy"] = ["node", "sortby_dir", "sortby_nulls"],
    };

    public static void Check(CompiledQuery compiled)
    {
        var sql = compiled.Query.Text;
        var tokens = Parser.Scan(sql);
        if (!tokens.IsSuccess) throw new QueryRejectedException("it could not be parsed.");
        if (tokens.Value.Tokens.Any(t => t.Token is Token.SqlComment or Token.CComment))
            throw new QueryRejectedException("comments are not allowed.");

        var parsed = Parser.Parse(sql);
        if (!parsed.IsSuccess) throw new QueryRejectedException("it could not be parsed.");
        var statements = parsed.Value.Stmts;
        if (statements.Count != 1) throw new QueryRejectedException("exactly one statement is allowed.");
        if (statements[0].Stmt.NodeCase != Node.NodeOneofCase.SelectStmt)
            throw new QueryRejectedException("only SELECT is allowed.");

        var select = statements[0].Stmt.SelectStmt;
        var limit = select.LimitCount?.NodeCase == Node.NodeOneofCase.AConst ? select.LimitCount.AConst.Ival?.Ival : null;
        if (limit is null or < 1 or > QueryGuard.MaxRowLimit) throw new QueryRejectedException("a row limit is required.");

        Walk(select, compiled);
    }

    private static void Walk(IMessage message, CompiledQuery compiled)
    {
        // Node is only a wrapper around one of the real types.
        if (message is Node node)
        {
            var set = Node.Descriptor.Fields.InDeclarationOrder().FirstOrDefault(f => f.Accessor.HasValue(node));
            if (set is null) throw new QueryRejectedException("an empty node is not allowed.");
            Walk((IMessage)set.Accessor.GetValue(node), compiled);
            return;
        }

        var type = message.Descriptor.Name;
        if (!Allowed.TryGetValue(type, out var allowed)) throw new QueryRejectedException($"'{type}' is not allowed.");
        Inspect(message, compiled);

        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            var value = field.Accessor.GetValue(message);
            if (IsEmpty(field, value) || field.Name == "location") continue;
            if (!allowed.Contains(field.Name)) throw new QueryRejectedException($"'{type}.{field.Name}' is not allowed.");

            if (value is IMessage child) Walk(child, compiled);
            else if (field.IsRepeated && field.FieldType == FieldType.Message)
                foreach (IMessage item in (IList)value) Walk(item, compiled);
        }
    }

    private static bool IsEmpty(FieldDescriptor field, object? value) => value switch
    {
        null => true,
        IList list when field.IsRepeated => list.Count == 0,
        bool flag => !flag,
        int number => number == 0,
        uint number => number == 0,
        long number => number == 0,
        string text => text.Length == 0,
        ByteString bytes => bytes.Length == 0,
        Enum member => Convert.ToInt32(member) == 0,
        _ => false,
    };

    private static void Inspect(IMessage message, CompiledQuery compiled)
    {
        void Known(string identifier)
        {
            if (identifier.Length > 0 && !compiled.Identifiers.Contains(identifier))
                throw new QueryRejectedException($"'{identifier}' is not part of this card.");
        }

        static List<string> Names(IEnumerable<Node> nodes) => nodes.Select(n =>
            n.NodeCase == Node.NodeOneofCase.String ? n.String.Sval
                : throw new QueryRejectedException("only plain names are allowed.")).ToList();

        switch (message)
        {
            case SelectStmt select when select.Op != SetOperation.SetopNone:
                throw new QueryRejectedException("set operations are not allowed.");
            case SelectStmt select when select.LimitOption is not (LimitOption.Count or LimitOption.Default):
                throw new QueryRejectedException("this row limit is not allowed.");
            case ResTarget target:
                Known(target.Name);
                break;
            case ColumnRef column:
                Names(column.Fields).ForEach(Known);
                break;
            case Alias alias:
                Known(alias.Aliasname);
                break;
            case RangeVar range:
                // An unqualified name must be a table that was also listed without a schema, which none are.
                var schema = range.Schemaname.Length == 0 ? null : range.Schemaname;
                if (!compiled.Tables.Contains((schema, range.Relname)))
                    throw new QueryRejectedException($"the table '{range.Relname}' is not part of this card.");
                break;
            case JoinExpr join when join.Jointype != JoinType.JoinLeft:
                throw new QueryRejectedException("only left joins are allowed.");
            case A_Expr expression:
                if (expression.Kind is not (A_Expr_Kind.AexprOp or A_Expr_Kind.AexprIn) ||
                    Names(expression.Name) is not [var symbol] || !Operators.Contains(symbol))
                    throw new QueryRejectedException("this operator is not allowed.");
                break;
            case FuncCall call:
                var name = Names(call.Funcname);
                // EXTRACT is written without a schema but parsed with PostgreSQL's own.
                if (name is ["pg_catalog", "extract"]) name = ["extract"];
                if (name is not [var function] || !Functions.Contains(function))
                    throw new QueryRejectedException($"the function '{string.Join(".", name)}' is not allowed.");
                break;
            case TypeName cast:
                var parts = Names(cast.Names);
                if (parts.Count > 1 && parts[0] == "pg_catalog") parts.RemoveAt(0);
                if (parts is not [var target2] || !Types.Contains(target2))
                    throw new QueryRejectedException("this type is not allowed.");
                break;
        }
    }
}
