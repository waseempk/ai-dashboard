using SqlParserDialect = SqlParser.Dialects.MySqlDialect;

namespace AIDashboards.Db.MySql;

/// <summary>MySQL and MariaDB.</summary>
public sealed class MySqlSqlDialect : ISqlDialect
{
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "SUM", "AVG", "MIN", "MAX", "COALESCE", "ROUND",
        "DATE_FORMAT", "FROM_DAYS", "TO_DAYS", "WEEKDAY", "YEAR", "MONTH", "MOD", "CONCAT",
    };

    public string Quote(string identifier) => "`" + identifier.Replace("`", "``") + "`";

    public string Amount(string expression) => $"ROUND({expression}, 4)";

    public string Average(string expression) => $"AVG({expression})";

    public string Bucket(string expression, string bucket, int financialYearStartMonth)
    {
        var start = financialYearStartMonth;
        // The parser used by the guard treats FLOOR as a special form, so whole parts are taken with ROUND:
        // floor(a / 12) is round((a - 5.5) / 12) for whole numbers a, and floor(m / 3) is round((m - 1) / 3).
        var year = $"ROUND((YEAR({expression}) * 12 + MONTH({expression}) - {start} - 5.5) / 12)";
        return bucket switch
        {
            "day" => $"DATE_FORMAT({expression}, '%Y-%m-%d')",
            // WEEKDAY counts from Monday, whatever the server's settings.
            "week" => $"DATE_FORMAT(FROM_DAYS(TO_DAYS({expression}) - WEEKDAY({expression})), '%Y-%m-%d')",
            "month" => $"DATE_FORMAT({expression}, '%Y-%m')",
            "year" => $"CONCAT({year})",
            "quarter" => $"CONCAT({year}, '-Q', ROUND((MOD(MONTH({expression}) + 12 - {start}, 12) - 1) / 3) + 1)",
            _ => throw new InvalidOperationException($"Unknown grouping '{bucket}'."),
        };
    }

    public string LimitPrefix(int rows) => "";

    public string LimitSuffix(int rows) => $"LIMIT {rows}";

    public void Verify(CompiledQuery compiled) => SqlParserGuard.Check(compiled, new SqlParserDialect(), Functions);
}
